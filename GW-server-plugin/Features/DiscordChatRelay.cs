using System;
using System.Collections.Generic;
using System.Text;

namespace GW_server_plugin.Features;

/// <summary>
///     Holds chat messages from Discord until the game can show them.
/// </summary>
/// <remarks>
///     A queue is needed because messages arrive at any time on a gRPC thread, while the game's chat should be used from
///     the main thread and only exists while a mission is loaded.
///     This class does not use any game types, so it can be tested without running the game.
/// </remarks>
internal static class DiscordChatRelay
{
    /// <summary> Longest sender name, in characters. </summary>
    internal const int MaxNameLength = 32;
    
    /// <summary> Longest message, in characters. </summary>
    internal const int MaxMessageLength = 200;
    
    /// <summary> How many messages can wait. Any more are refused, so that a flood in Discord cannot pile up. </summary>
    internal const int MaxWaiting = 20;
    
    /// <summary> How many messages one call of <see cref="SendWaiting" /> sends. </summary>
    internal const int MaxPerCall = 3;
    
    /// <summary> Messages that waited longer than this are dropped, as the conversation has moved on. </summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);
    
    // The game cannot send a string of 1300 bytes or more. Characters outside the basic alphabet take several bytes
    // each, so the size in bytes is limited as well. Together these stay well below 1300.
    private const int MaxNameBytes = 200;
    private const int MaxMessageBytes = 800;
    
    // Used from two threads: always lock it.
    private static readonly Queue<(DateTime ReceivedAt, string Text)> Waiting = new();
    
    /// <summary>
    ///     Adds a message from Discord to the queue. Can be called from any thread.
    /// </summary>
    /// <param name="sender"> The name of the sender. </param>
    /// <param name="message"> The message as written in Discord. </param>
    /// <param name="now"> The current time. </param>
    /// <returns> False if the message has no text (such as a picture) or if the queue is full. </returns>
    internal static bool Enqueue(string? sender, string? message, DateTime now)
    {
        var text = ToPlainLine(message, MaxMessageLength, MaxMessageBytes);
        if (text.Length == 0) return false;
        
        var name = ToPlainLine(sender, MaxNameLength, MaxNameBytes);
        lock (Waiting)
        {
            if (Waiting.Count >= MaxWaiting) return false;
            
            Waiting.Enqueue((now, $"<color=#5865F2>[DC]</color> {name}: {text}"));
            return true;
        }
    }
    
    /// <summary>
    ///     Sends the next few messages if the game can show them, and drops the ones that waited too long.
    ///     Call this from the main thread. It never throws, so it cannot disturb other listeners of the same event.
    /// </summary>
    /// <param name="canSend"> Tells whether the game can show a message right now. </param>
    /// <param name="send"> Shows a message in the game. </param>
    /// <param name="warn"> Writes a warning to the log. </param>
    /// <param name="now"> The current time. </param>
    internal static void SendWaiting(Func<bool> canSend, Action<string> send, Action<string> warn, DateTime now)
    {
        try
        {
            var dropped = DropExpired(now);
            if (dropped > 0)
                warn($"Dropped {dropped} Discord message(s) that could not be shown within {MaxWait.TotalSeconds} seconds.");
            
            for (var i = 0; i < MaxPerCall; i++)
            {
                if (!canSend() || !TryDequeue(out var text)) return;
                send(text);
            }
        }
        catch (Exception exception)
        {
            // The message that failed has already left the queue, so the next call continues with the one after it.
            warn($"Could not show a Discord message in the game: {exception}");
        }
    }
    
    private static int DropExpired(DateTime now)
    {
        var dropped = 0;
        lock (Waiting)
        {
            // The oldest message is always at the front.
            while (Waiting.Count > 0 && now - Waiting.Peek().ReceivedAt > MaxWait)
            {
                Waiting.Dequeue();
                dropped++;
            }
        }
        
        return dropped;
    }
    
    private static bool TryDequeue(out string text)
    {
        lock (Waiting)
        {
            text = Waiting.Count > 0 ? Waiting.Dequeue().Text : "";
            return text.Length > 0;
        }
    }
    
    /// <summary>
    ///     Turns text from Discord into a single line that is safe to show in the game's chat: no line breaks, no working
    ///     rich text tags, and a limited length. Text that is too long ends in "...".
    /// </summary>
    /// <param name="input"> The text to convert. </param>
    /// <param name="maxLength"> The most characters to keep. </param>
    /// <param name="maxBytes"> The most bytes to keep. </param>
    internal static string ToPlainLine(string? input, int maxLength, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        
        // Splitting on null splits on any whitespace, including line breaks. Without this, a message with a line break
        // could imitate a line from the server or from another player.
        var words = input!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var line = string.Join(" ", words);
        
        var result = new StringBuilder();
        var bytes = 0;
        var position = 0;
        while (position < line.Length)
        {
            // An emoji can take two chars. Keep them together, as half an emoji is not valid text.
            var isPair = position + 1 < line.Length && char.IsSurrogatePair(line[position], line[position + 1]);
            var charCount = isPair ? 2 : 1;
            
            // An empty tag behind "<" keeps the game from reading the text as a rich text tag. The game does the same
            // with messages from players.
            var part = line[position] == '<' ? "<<i></i>" : line.Substring(position, charCount);
            
            position += charCount;
            bytes += Encoding.UTF8.GetByteCount(part);
            if (position > maxLength || bytes > maxBytes) return result.Append("...").ToString();
            
            result.Append(part);
        }
        
        return result.ToString();
    }
}
