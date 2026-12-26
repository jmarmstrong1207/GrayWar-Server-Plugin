using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Configuration;
using Com.Graywar.NoServerManager.Proto;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Core.Utils;
using GW_server_plugin.Events;
using GW_server_plugin.Features.CommandUtils;
using GW_server_plugin.Helpers;
using NuclearOption.ModdingApi;
using NuclearOption.Networking;
using Steamworks;
using UnityEngine;

namespace GW_server_plugin.Features.Protobuf_IPC;

/// <summary>
/// Manages the embedded plugin GRPC client for the graywar NOServerManager 
/// </summary>
public class GrpcClientManager
{
    // ReSharper disable once PrivateFieldCanBeConvertedToLocalVariable
    private readonly ConfigEntry<string> _serverName;
    private readonly ConfigEntry<string> _centralHost;
    private readonly ConfigEntry<uint> _centralPort;
    private ChannelCredentials? _sslCredentials;
    
    private CancellationTokenSource? _monitorCts;
    private CancellationTokenSource? _chatCts;
    
    internal EdgeAgentService.EdgeAgentServiceClient? Client;
    internal IClientStreamWriter<ChatLog>? ChatLogStream;
    
    /// <summary>
    /// 
    /// </summary>
    /// <param name="config"></param>
    public GrpcClientManager(ConfigFile config)
    {
        var enable = config.Bind(PluginConfig.RpcSection, "enable", true);
        _serverName = config.Bind(PluginConfig.RpcSection, "server name", "graywar",
            "Name the server will report to the manager");
        _centralHost = config.Bind(PluginConfig.RpcSection, "central hostname", "graywar.no",
            "Hostname or IP of the manager");
        _centralPort = config.Bind(PluginConfig.RpcSection, "central port", 50051u,
            new ConfigDescription("Port of the manager", new AcceptableValueRange<uint>(0, 65535)));
        if (!enable.Value) return;
        try
        {
            _sslCredentials = new SslCredentials(
                File.ReadAllText("CA/ca.crt"),
                new KeyCertificatePair(
                    File.ReadAllText($"CA/{_serverName.Value}.crt"),
                    File.ReadAllText($"CA/{_serverName.Value}.key")
                )
            );
        }
        catch (FileNotFoundException e)
        {
            GwServerPlugin.Logger.LogWarning($"Failed to find file: {e.FileName}. Disabling gRPC.");
            return;
        }
        catch (DirectoryNotFoundException)
        {
            GwServerPlugin.Logger.LogWarning("Failed to find CA Directory. Disabling gRPC.");
            return;
        }
        catch (Exception e)
        {
            GwServerPlugin.Logger.LogError(
                $"Failed to find load gRPC: {e.Message}. Disabling gRPC. Stacktrace:\n{e.StackTrace}");
        }
        
        // Discord messages are received on a gRPC thread. This timer shows them from the game's main thread.
        TimeEvents.EverySecond += ShowDiscordMessages;
        
        _ = CancelMonitorOnShutdown();
        ConnectAndMonitor();
    }
    
    private async Task CancelMonitorOnShutdown()
    {
        try
        {
            await Task.Delay(Timeout.Infinite, GwServerPlugin.shutdownCts.Token);
        }
        catch (OperationCanceledException)
        {
            _monitorCts?.Cancel();
        }
    }
    
    private async void ConnectAndMonitor()
    {
        try
        {
            _monitorCts?.Cancel();
            _monitorCts = new CancellationTokenSource();
            var token = _monitorCts.Token;
            
            var channel = new Channel(_centralHost.Value, Convert.ToInt32(_centralPort.Value), _sslCredentials);
            Connect(channel);
            var lastState = channel.State;
            
            await Task.WhenAny(channel.WaitForStateChangedAsync(lastState),
                Task.Delay(Timeout.Infinite, token));
            if (token.IsCancellationRequested)
                return;
            lastState = channel.State;
            
            GwServerPlugin.Logger.LogDebug($"gRPC Channel state changed to: {lastState}");
            
            while (!token.IsCancellationRequested)
            {
                await Task.WhenAny(channel.WaitForStateChangedAsync(lastState),
                    Task.Delay(Timeout.Infinite, token));
                if (token.IsCancellationRequested)
                    return;
                lastState = channel.State;
                
                GwServerPlugin.Logger.LogDebug($"gRPC Channel state changed to: {lastState}");
                
                switch (lastState)
                {
                    case ChannelState.Idle:
                        GwServerPlugin.Logger.LogInfo(
                            "gRPC Channel is Idle. Forcing connection attempt to wake it up...");
                        _ = channel.ConnectAsync();
                        break;
                    
                    case ChannelState.Connecting:
                        GwServerPlugin.Logger.LogDebug("Channel is attempting to connect...");
                        break;
                    
                    case ChannelState.TransientFailure:
                        GwServerPlugin.Logger.LogWarning(
                            "Connection lost or failed. gRPC will automatically backoff and retry.");
                        break;
                    
                    case ChannelState.Ready:
                        GwServerPlugin.Logger.LogInfo("Channel is Ready! Establishing streams...");
                        Connect(channel);
                        break;
                    case ChannelState.Shutdown:
                        GwServerPlugin.Logger.LogInfo("Channel was explicitly shut down. Stopping monitor.");
                        return;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
        }
        catch (OperationCanceledException)
        {
            GwServerPlugin.Logger.LogInfo("Connection monitoring task was cancelled.");
        }
        catch (Exception ex)
        {
            GwServerPlugin.Logger.LogError($"Critical error in connection monitor: {ex.Message}");
        }
    }
    
    /// <summary>
    /// 
    /// </summary>
    /// <returns></returns>
    private void Connect(ChannelBase channel)
    {
        var token = _monitorCts!.Token;
        Client = new EdgeAgentService.EdgeAgentServiceClient(channel);
        
        // This method also runs on every reconnect. Close the previous chat stream first, or messages would show up twice.
        _chatCts?.Cancel();
        _chatCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _ = KeepChatStreamOpen(Client, _chatCts.Token);
        
        BanInputBehaviour(Client.SubscribeToBans(new Empty(), new CallOptions(cancellationToken: token)));
        CommandBehaviour(Client.SubscribeToCommands(new CallOptions(cancellationToken: token)));
        _ = StatusRequestBehaviour(Client.StatusStream(new CallOptions(cancellationToken: token)), GwServerPlugin.shutdownCts.Token);
    }
    
    private void CommandBehaviour(AsyncDuplexStreamingCall<CommandResult, Command> stream)
    {
        stream.ResponseStream.ForEachAsync(async data =>
        {
            if (!data.Result)
            {
                _ = CommandService.ExecuteConsoleCommand(data.Name, [.. data.Arguments], data.PermLevel);
                return;
            }
            
            // An exception that leaves this handler ends the stream, and with it all later commands. Report it as a failed
            // command instead.
            ChatCommandResult result;
            try
            {
                result = await CommandService.ExecuteConsoleCommand(data.Name, [.. data.Arguments], data.PermLevel);
            }
            catch (Exception exception)
            {
                GwServerPlugin.Logger.LogError($"Command {data.Name} from the manager failed: {exception}");
                result = new ChatCommandResult
                {
                    Success = false,
                    Message = $"Command {data.Name} failed: {exception.Message}"
                };
            }
            
            await stream.RequestStream.WriteAsync(new CommandResult
            {
                RequestID = data.RequestID,
                Ok = result.Success,
                Result = result.Message ?? "" // Protobuf does not accept null, and a command may leave this empty.
            });
        });
    }
    
    private static void BanInputBehaviour(AsyncServerStreamingCall<BanRequest> stream)
    {
        stream.ResponseStream.ForEachAsync(data =>
        {
            try
            {
                if (data.ShouldBeBanned)
                    PlayerUtils.BanPlayer(data.SteamID, data.Reason, null, false);
                else
                    AllowBanListUtils.UnbanAndRemoveId(
                        Globals.NetworkManagerNuclearOptionInstance.Authenticator.BanList,
                        Globals.DedicatedServerManagerInstance.Config.BanListPaths[0],
                        new CSteamID(data.SteamID));
            }
            catch (Exception exception)
            {
                // Log the error instead of returning it: a failed task ends the stream, and with it all later bans.
                GwServerPlugin.Logger.LogError($"Could not apply a ban change from the manager: {exception}");
            }
            
            return Task.CompletedTask;
        });
    }
    
    
    private static StatusResponse GetCurrentStatus()
    {
        var missionKey = NetworkManagerNuclearOption.i?.DedicatedServerManager?.currentMissionOption.Key;
        var name = missionKey?.TryGetKey(out var key) ?? false ? key.Name : missionKey?.Name;
        
        try
        {
            return new StatusResponse
            {
                Ok = true,
                MaxPlayers = (uint)Globals.NetworkManagerNuclearOptionInstance.Server.PeerConfig.MaxConnections,
                PlayerNumber = (uint)PlayerUtils.GetPlayerCount(),
                MissionName = name ?? "Not started",
                MissionStart = DateTime.UtcNow.AddSeconds(-MissionService.CurrentMissionTime).ToTimestamp(),
                LastRestart = DateTime.UtcNow.AddSeconds(-Time.realtimeSinceStartup).ToTimestamp()
            };
        }
        catch (NullReferenceException)
        {
            return new StatusResponse
            {
                Ok = false,
                MaxPlayers = 0u,
                PlayerNumber = 0u,
                MissionName = "Not started",
                MissionStart = DateTime.UtcNow.AddSeconds(-MissionService.CurrentMissionTime).ToTimestamp(),
                LastRestart = DateTime.UtcNow.AddSeconds(-Time.realtimeSinceStartup).ToTimestamp()
            };
        }
    }
    
    private static async Task StatusRequestBehaviour(
        AsyncClientStreamingCall<StatusResponse, Empty> stream,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var msg = GetCurrentStatus();
                await stream.RequestStream.WriteAsync(msg);
                
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            }
            catch (Exception exception)
            {
                GwServerPlugin.Logger.LogInfo(exception.ToString());
                GwServerPlugin.Logger.LogInfo(exception.StackTrace);
                throw;
            }
        }
    }
    
    /// <summary>
    ///     Keeps the chat stream open until the token is cancelled. If the stream ends, it is opened again after a pause.
    /// </summary>
    /// <remarks>
    ///     The stream used to stay closed after its first error, so no Discord message reached the game until the plugin
    ///     connected again.
    /// </remarks>
    private async Task KeepChatStreamOpen(EdgeAgentService.EdgeAgentServiceClient client, CancellationToken token)
    {
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var openedAt = DateTime.UtcNow;
            var reason = await ReadChatStream(client, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;
            
            // A stream that worked for a while starts counting from zero again.
            if (DateTime.UtcNow - openedAt > TimeSpan.FromMinutes(1)) failures = 0;
            failures++;
            
            // Only the first failure in a row is logged, to keep the log short while the manager is offline.
            if (failures == 1)
                GwServerPlugin.Logger.LogWarning($"Chat link to Discord ended ({reason}). Trying again until it is back.");
            
            // Wait 5 seconds longer after each failure, up to a minute. WhenAny does not throw when the token is cancelled.
            var delay = TimeSpan.FromSeconds(Math.Min(60, 5 * failures));
            await Task.WhenAny(Task.Delay(delay, token)).ConfigureAwait(false);
        }
    }
    
    /// <summary>
    ///     Opens the chat stream and passes on Discord messages until the stream ends. Never throws.
    /// </summary>
    /// <returns> Why the stream ended, for the log. </returns>
    private async Task<string> ReadChatStream(EdgeAgentService.EdgeAgentServiceClient client, CancellationToken token)
    {
        try
        {
            using var call = client.SendChatLogsStream(new CallOptions(cancellationToken: token));
            
            // The same call also carries the game's chat to Discord.
            ChatLogStream = call.RequestStream;
            
            while (await call.ResponseStream.MoveNext().ConfigureAwait(false))
                ReceiveDiscordMessage(call.ResponseStream.Current);
            
            return "closed by the manager";
        }
        catch (Exception exception)
        {
            return exception.Message;
        }
    }
    
    /// <summary>
    ///     Queues a Discord message. Runs on a gRPC thread, so it does not touch the game.
    /// </summary>
    private static void ReceiveDiscordMessage(ChatBack data)
    {
        var queued = DiscordChatRelay.Enqueue(data.SenderName, data.Message, DateTime.UtcNow);
        
        // Logged even if it is not shown: this tells whether a missing message got lost before or after this point.
        var note = queued ? "" : " (not shown: no text, or too many messages waiting)";
        GwServerPlugin.Logger.LogInfo($"Discord message from {data.SenderName}{note}: {data.Message}");
    }
    
    /// <summary>
    ///     Shows queued Discord messages in the game. Runs every second on the main thread.
    /// </summary>
    private static void ShowDiscordMessages()
    {
        DiscordChatRelay.SendWaiting(
            ChatUtils.CanSendToAll,
            text => ServerChat.SendToAll(text, PluginConfig.DiscordTts!.Value),
            GwServerPlugin.Logger.LogWarning,
            DateTime.UtcNow);
    }
}