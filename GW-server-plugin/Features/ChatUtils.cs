using System.Text.RegularExpressions;
using NuclearOption.Chat;
using NuclearOption.Networking;
using GW_server_plugin.Helpers;
using NuclearOption.ModdingApi;

namespace GW_server_plugin.Features;

/// <summary>
///     Manages server chat functionality.
/// </summary>
public static class ChatUtils
{
    /// <summary>
    ///     Sends a chat message to all clients.
    /// </summary>
    /// <param name="message"> The message to send. </param>
    public static void SendChatMessageAsServer(string message)
    {
        // Globals.ChatManagerInstance throws while no mission is loaded, so it cannot be used for this check. The error made
        // the broadcast timer try again every frame.
        if (!CanSendToAll()) return;
        ServerChat.SendToAll($"{PluginConfig.ServerBroadcastName!.Value}: {message}", true);
    }

    /// <summary>
    ///     Whether the game can send a message to everyone right now.
    /// </summary>
    /// <returns> False while no mission is loaded and while one is still loading. </returns>
    internal static bool CanSendToAll()
    {
        var chat = ChatManager.i;
        return chat != null && chat.IsServer;
    }

    /// <summary>
    ///     Sends a private chat message to a player (sender visible).
    /// </summary>
    /// <param name="message"> The message to send. </param>
    /// <param name="targetPlayer"> The player to send the message to. </param>
    /// <param name="sender"> The player that sends the message. </param>
    public static void SendPrivateChatMessage(string message, Player targetPlayer, Player? sender = null)
    {
        var actualMessage = sender == null ? $"{PluginConfig.ServerBroadcastName!.Value}: {message}" : $"{sender.MentionArg}: {message}";

        ServerChat.SendToPlayer(new PlayerHandle(targetPlayer), actualMessage, true);
        
        GwServerPlugin.Logger.LogInfo($"Sent private message to {targetPlayer.GetLogName()}: {actualMessage}");
    }
    
    /// <summary>
    ///     Replaces all mentions in <paramref name="message"/> with the name of the player associated with them.
    /// </summary>
    /// <param name="message">message to change</param>
    /// <returns>number of mentions replaced.</returns>
    public static string ReplaceMentionsWithNames(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || !message.Contains("[@"))
            return message;
        
        return Regex.Replace(message, @"\[@\d+\]", match =>
        {
            var mention = match.Value;
            if (!ChatHelper.TryReadMention(mention, 0, out var steamId, out _) ||
                !PlayerUtils.TryFindPlayerBySteamId(steamId.m_SteamID, out var player))
                return match.Value;
            return player!.GetDisplayName();
        });
    }
    
}
