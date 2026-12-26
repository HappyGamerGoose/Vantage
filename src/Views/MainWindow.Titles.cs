// SPDX-License-Identifier: MIT
// Vantage — MainWindow.Titles.cs
//
// Auto-naming logic for conversations. The opening words of the first message
// stand in at once; the model then replaces them with a name of two words.
// Without this, every chat would read "New conversation" until the user
// manually renames it — disorienting for long sessions.

using System.IO;
using Vantage.Models;
using Vantage.Services.Agent;

namespace Vantage;

public sealed partial class MainWindow
{
    // Longer than a slow free model takes for two words.
    private static readonly TimeSpan NamingBudget = TimeSpan.FromSeconds(60);
    private readonly HashSet<string> _chatsBeingNamed = new();

    private void ApplyTitleFromMessage(Conversation conversation, ChatMessage message)
    {
        if (conversation.Title != "New conversation" && conversation.Title != "Welcome to Vantage")
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(message.Text))
        {
            conversation.Title = ChatNamer.OpeningWords(message.Text);
        }
        else if (!string.IsNullOrWhiteSpace(message.ImagePath))
        {
            conversation.Title = Path.GetFileName(message.ImagePath);
        }
    }

    /// <summary>
    /// Has the model name a chat that still carries the opening words of its
    /// first message. Runs beside the answer and never holds it up. A provider
    /// that fails leaves the opening words, and is asked again when the answer
    /// has ended and with the next message.
    /// </summary>
    private async Task NameChatAsync(Conversation conversation, Provider provider)
    {
        var first = conversation.Messages.FirstOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase))?.Text;
        if (!ChatNamer.NeedsName(conversation.Title, first) || !_chatsBeingNamed.Add(conversation.Id)) return;

        var standIn = conversation.Title;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var limit = new CancellationTokenSource(NamingBudget);
            var name = await ChatNamer.AskAsync(LMMEngine.Create(provider), first!, limit.Token);
            CommonUtils.LogDiagnostic("chat-name", $"given={name is not null} elapsed={watch.ElapsedMilliseconds}ms");

            // The user may have renamed or deleted the chat in the meantime.
            if (name is null || conversation.Title != standIn || !Conversations.Contains(conversation)) return;
            conversation.Title = name;
            if (ReferenceEquals(_activeConversation, conversation)) ConversationTitleBlock.Text = name;

            // Every answer is saved when it ends, the name with it. Saving now would
            // drop a chat reply that is still empty, and the answer would be lost.
            if (_responseCts is null) await PersistAsync();
        }
        catch (Exception ex)
        {
            CommonUtils.LogDiagnostic("chat-name-failed", $"elapsed={watch.ElapsedMilliseconds}ms error={ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _chatsBeingNamed.Remove(conversation.Id);
        }
    }
}
