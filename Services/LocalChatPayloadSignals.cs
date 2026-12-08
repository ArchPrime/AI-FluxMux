using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FluxMux.Avalonia.Services;

public static class LocalChatPayloadSignals
{
    private static readonly Regex XmlShellCommandRegex = new(
        @"<(?<tag>execute_command|run_command)\b[\s\S]*?<command>(?<cmd>[\s\S]*?)</command>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex XmlFileToolRegex = new(
        @"<(?<tag>read_file|write_to_file|replace_in_file|search_replace|apply_diff|apply_patch|write|write_file|create_file|read|edit|str_replace|multi_edit|list_files|search_files)\b[\s\S]*?<(?:path|file_path|target_file|target|file)>(?<path>[^<]+)</(?:path|file_path|target_file|target|file)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // XML-style tool call format: <function=name><parameter=key>value</parameter></function>
    // Used by models that emit tool calls as XML inside <tool_call> blocks.
    private static readonly Regex XmlFunctionCallRegex = new(
        @"<function=(?<name>[A-Za-z0-9_\-\.]+)>(?<body>[\s\S]*?)(?:</function>|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex XmlParameterRegex = new(
        @"<parameter=(?<key>[A-Za-z0-9_\-\.]+)>(?<value>[\s\S]*?)</parameter>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // XML-style tool call format: <parameter>key</parameter>value
    private static readonly Regex XmlParameterNoEqualsRegex = new(
        @"<parameter>(?<key>[^<]+)</parameter>\s*(?<value>[\s\S]*?)(?=</function>|</tool>|</tool_call>|</tool_calls>|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // XML-style tool call format: <tool_calls><tool><tool_name>name</tool_name><parameter>key</parameter>value</tool></tool_calls>
    private static readonly Regex ToolCallsBlockRegex = new(
        @"<tool_calls>(?<body>[\s\S]*?)(?:</tool_calls>|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ToolBlockRegex = new(
        @"<tool>(?<body>[\s\S]*?)(?:</tool>|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ToolNameRegex = new(
        @"<tool_name>(?<name>[^<]+)</tool_name>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ToolParameterRegex = new(
        @"<parameter>(?<key>[^<]+)</parameter>\s*(?<value>[\s\S]*?)(?=</tool>|<tool_name>|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ImageUrlInTextRegex = new(
        @"https?://[^\s""'<>]+?\.(?:png|jpe?g|gif|webp|bmp|svg)(?:\?[^\s""'<>]*)?|data:image/|!\[[^\]]*\]\(\s*https?://|<img\b[^>]*\bsrc\s*=\s*[""']https?://|encrypted-tbn\d*\.gstatic\.com|googleusercontent\.com",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool MessageRoleCanCarryPictures(string? role)
    {
        var value = (role ?? string.Empty).Trim();
        return value.Equals("user", StringComparison.OrdinalIgnoreCase)
               || value.Equals("tool", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MessageRoleMayHaveInlineImageUrls(string? role)
        => (role ?? string.Empty).Trim().Equals("user", StringComparison.OrdinalIgnoreCase);

    public static bool PayloadHasImage(JsonObject payload)
    {
        if (payload["messages"] is JsonArray messages)
        {
            foreach (var msg in messages.OfType<JsonObject>())
            {
                if (MessageHasPictures(msg))
                {
                    return true;
                }
            }
        }

        return NodeHasImage(payload["images"]);
    }

    public static bool LatestUserTurnHasImage(JsonObject payload)
    {
        if (NodeHasImage(payload["images"]))
        {
            return true;
        }

        if (payload["messages"] is not JsonArray messages)
        {
            return false;
        }

        var lastUser = LastUserMessage(payload);
        if (lastUser is not null && NodeHasImage(lastUser["content"]))
        {
            return true;
        }

        // Cline takes screenshots as tool results after the user text.
        var seenLastUser = false;
        foreach (var node in messages.OfType<JsonObject>())
        {
            if (ReferenceEquals(node, lastUser))
            {
                seenLastUser = true;
                continue;
            }

            if (!seenLastUser)
            {
                continue;
            }

            if (Str(node, "role").Equals("tool", StringComparison.OrdinalIgnoreCase)
                && NodeHasStructuredImage(node["content"]))
            {
                return true;
            }
        }

        return false;
    }

    public const int MaxForwardedImages = 1;
    public const string PictureOmittedMark = "[picture omitted]";
    public const string PictureDropNote =
        "Older pictures were not forwarded to llama-server. This Client-app chat can continue. Attach the picture in the Client app on the next message if llama-server needs that frame. The latest pictures, plus any you attach on this turn, are visible.";

    /// <summary>
    /// Drops older pictures from the forwarded pack so llama-server only sees
    /// the few most recent, plus any on the latest user turn. The Client app
    /// still has the full album.
    /// </summary>
    public static int KeepMostRecentImages(JsonObject payload, int maxImages = MaxForwardedImages)
    {
        if (payload is null || maxImages < 1)
        {
            return 0;
        }

        var kept = 0;
        var dropped = 0;
        if (payload["images"] is JsonArray topImages)
        {
            TrimImageList(topImages, maxImages, ref kept, ref dropped);
            if (topImages.Count == 0)
            {
                payload.Remove("images");
            }
        }

        var lastUser = LastRealUserMessage(payload);
        if (lastUser is not null && MessageHasPictures(lastUser))
        {
            var pinned = 0;
            var unused = 0;
            lastUser["content"] = TrimImagesFromNode(lastUser["content"], int.MaxValue, ref pinned, ref unused);
        }

        if (payload["messages"] is JsonArray messages)
        {
            for (var i = messages.Count - 1; i >= 0; i--)
            {
                if (messages[i] is not JsonObject msg || !MessageHasPictures(msg) || ReferenceEquals(msg, lastUser))
                {
                    continue;
                }

                msg["content"] = TrimImagesFromNode(msg["content"], maxImages, ref kept, ref dropped);
            }
        }

        if (dropped > 0)
        {
            // The picture-drop note ("Older pictures were not forwarded to llama-server...") was
            // removed (12/8): it was wrong for Basalt (which has vision built in, not "llama-server")
            // and redundant (the VIBE STATE already strips it). The pictures are still dropped;
            // the note is no longer injected into the payload.
        }

        return dropped;
    }

    public static bool StripImagesFromPayload(JsonObject payload)
    {
        var changed = false;
        if (payload["images"] is not null)
        {
            payload.Remove("images");
            changed = true;
        }

        if (payload["messages"] is not JsonArray messages)
        {
            return changed;
        }

        foreach (var msg in messages.OfType<JsonObject>())
        {
            if (!NodeHasImage(msg["content"]))
            {
                continue;
            }

            msg["content"] = StripImagesFromNode(msg["content"]);
            changed = true;
        }

        return changed;
    }

    public static bool PayloadWantsThinking(JsonObject payload)
    {
        if (payload["chat_template_kwargs"] is JsonObject kwargs
            && kwargs["enable_thinking"] is JsonValue thinkFlag
            && thinkFlag.TryGetValue<bool>(out var enabled)
            && enabled)
        {
            return true;
        }

        if (payload["enable_thinking"] is JsonValue topThink
            && topThink.TryGetValue<bool>(out var topEnabled)
            && topEnabled)
        {
            return true;
        }

        return false;
    }

    public static bool PayloadHasToolCalls(JsonObject payload)
    {
        if (payload["messages"] is not JsonArray messages)
        {
            return false;
        }

        foreach (var node in messages)
        {
            if (node is not JsonObject msg)
            {
                continue;
            }

            if (msg["tool_calls"] is JsonArray { Count: > 0 })
            {
                return true;
            }

            var role = Str(msg, "role");
            if (role.Equals("tool", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var content = msg["content"]?.ToString() ?? string.Empty;
            if (content.Contains("tool_result", StringComparison.OrdinalIgnoreCase)
                || content.Contains("<tool", StringComparison.OrdinalIgnoreCase)
                || content.Contains("[tool", StringComparison.OrdinalIgnoreCase)
                || content.Contains("tool_call", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Note added to the newest message the first time the model repeats a command, so the
    /// model is told what the operator would otherwise have to type. Seen in practice: a
    /// listing whose filter excluded every file returned nothing, and the model kept running
    /// the identical command, waiting for a different answer.
    /// </summary>
    public const string RepeatedCommandNudge =
        "Note from AI-FluxMux: you just ran exactly the same command as your previous step. "
        + "If its result did not give you what you need, running it again will not either. "
        + "Work out why it returned what it did (for example a filter that excludes everything, "
        + "a wrong path, or output that is not captured) and try a different command.";

    /// <summary>
    /// The note for a run of <paramref name="times"/> identical commands: the plain nudge for the
    /// first repeat, a firmer one after that. It goes with every repeat, including a turn the
    /// operator chose to send anyway, so the model is told each time rather than only once.
    /// </summary>
    public static string RepeatedCommandNote(int times)
        => times <= 2
            ? RepeatedCommandNudge
            : "Note from AI-FluxMux: you have now run exactly the same command "
              + times.ToString(System.Globalization.CultureInfo.InvariantCulture)
              + " times in a row, and it cannot return anything different. Do not run it again. "
              + "Say what you expected it to show, check why it did not (for example a filter that "
              + "excludes everything, or a wrong path), and take a different step.";

    /// <summary>A run of this many failed tool calls in a row gets a note to the model.</summary>
    public const int FailedToolRunNoteAt = 3;

    /// <summary>
    /// The note for <paramref name="failed"/> failed tool calls in a row. In the operator's Cline
    /// history there were 93 runs of three or more failures in a row (longest 11), and Cline stops
    /// a task after six errors in a row. Different commands each time, so the repeat note does
    /// not catch it; what helps is telling the model to read the errors and change approach.
    /// </summary>
    public static string FailedToolRunNote(int failed)
        => FailedToolRunNote(Enumerable.Repeat(string.Empty, failed).ToList());

    /// <summary>
    /// The note for the trailing failures (newest first): the count, what the latest failure means
    /// and what to do instead where its kind is known, and the general advice otherwise. Only what
    /// AI-FluxMux observed (counts and error kinds), none of the model's words.
    /// </summary>
    public static string FailedToolRunNote(IReadOnlyList<string> failures)
    {
        var failed = failures.Count;
        var kind = failed > 0 ? ClassifyToolFailure(failures[0]) : ToolFailureKind.Other;
        var sameKind = kind != ToolFailureKind.Other && failures.All(f => ClassifyToolFailure(f) == kind);
        var advice = FailureAdvice(kind);
        return "Note from AI-FluxMux: your last "
               + failed.ToString(System.Globalization.CultureInfo.InvariantCulture)
               + " tool calls all failed" + (sameKind ? " the same way" : string.Empty) + ". "
               + (failed >= 5
                   ? "Stop and read the error messages above before doing anything else. "
                   : "Read the error messages above before the next step. ")
               + (advice.Length > 0
                   ? advice + " Trying the same thing again, or a small variation of it, is unlikely to work."
                   : "Trying the same thing again, or a small variation of it, is unlikely to work. "
                     + "Change approach: check that the path, command or tool you are using exists and is "
                     + "spelled correctly, or take a smaller step that you can confirm works.");
    }

    /// <summary>
    /// Tool results since the latest message the person wrote: how long the model has been
    /// working on its own in this Client-app turn. The Closed-loop mill ceiling compares THIS,
    /// not the chat's whole tool history. Counting the whole chat paused a productive Harness
    /// chat (25 Nov, fantasy-rpg: 272 tool calls over 10 turns, at most 60 in one turn, 6
    /// errors, the last turn 22 different edits then a syntax and a browser check) simply for
    /// being long — every long chat reaches any fixed total. A runaway is many calls in one go
    /// with no word from the person; the other Mill rules judge whether recent work is useful.
    /// </summary>
    public static int CountToolResultsSinceHumanMessage(JsonObject payload)
    {
        if (payload["messages"] is not JsonArray messages)
        {
            return 0;
        }

        var count = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject message)
            {
                continue;
            }

            if (LocalToolResultClearing.IsToolResult(message))
            {
                count++;
                continue;
            }

            if (Str(message, "role").Equals("user", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(ContextEngine.ConversationText.HumanPart(MessageText(message))))
            {
                break;
            }
        }

        return count;
    }

    /// <summary>
    /// How many of the newest tool results failed in a row. Counting stops at the first result that
    /// succeeded, or at a message the person wrote (new guidance resets the run).
    /// </summary>
    public static int CountTrailingFailedToolResults(JsonObject payload)
        => TrailingFailedToolResults(payload).Count;

    /// <summary>The texts of the newest tool results that failed in a row, newest first (see <see cref="CountTrailingFailedToolResults"/>).</summary>
    public static List<string> TrailingFailedToolResults(JsonObject payload)
    {
        var failures = new List<string>();
        if (payload["messages"] is not JsonArray messages)
        {
            return failures;
        }

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject message)
            {
                continue;
            }

            if (LocalToolResultClearing.IsToolResult(message))
            {
                var text = MessageText(message);
                if (!IsFailedToolResult(text))
                {
                    break;
                }

                failures.Add(text);
                continue;
            }

            if (Str(message, "role").Equals("user", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(ContextEngine.ConversationText.HumanPart(MessageText(message))))
            {
                break;
            }
        }

        return failures;
    }

    /// <summary>What kind of failure a tool result reports, where the fix is known (28 Nov).</summary>
    public enum ToolFailureKind
    {
        Other,
        TooLarge,
        TextNotFound,
        TextNotUnique,
        FileExists,
        PathNotFound,
        TooSlow,
        PlanMode,
    }

    // Matched against the error texts Client apps return. Taken from the operator's 108 Cline chats
    // (28 Nov): search timed out or aborted 751, edit text not found 309, command timed out or
    // aborted 272, editor input too large 208, file exists but old_text missing 102, file not
    // found 45, text found more than once 44, blocked in plan mode 21; plus "emitted invalid JSON
    // arguments", which is a too-large call cut off mid-way. Order matters: the first match wins.
    private static readonly (ToolFailureKind Kind, Regex Pattern)[] FailurePatterns =
    [
        (ToolFailureKind.PlanMode, new Regex(@"plan mode", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (ToolFailureKind.TooLarge, new Regex(@"input too large|exceeding the recommended limit|invalid JSON arguments|could not be parsed as JSON|unterminated string|unexpected end of (JSON|input)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (ToolFailureKind.TextNotUnique, new Regex(@"multiple occurrences|more than one (match|occurrence)|found \d+ (matches|occurrences)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (ToolFailureKind.TextNotFound, new Regex(@"text not found|no replacement performed|old_text (was )?not found|could not find the text|search string not found", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (ToolFailureKind.FileExists, new Regex(@"already exists", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (ToolFailureKind.PathNotFound, new Regex(@"ENOENT|no such file or directory|cannot find path|could not find (a part of )?the path|does not exist", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (ToolFailureKind.TooSlow, new Regex(@"timed out|timeout|was aborted|execution aborted|operation aborted", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    public static ToolFailureKind ClassifyToolFailure(string? text)
    {
        var value = text ?? string.Empty;
        foreach (var (kind, pattern) in FailurePatterns)
        {
            if (pattern.IsMatch(value))
            {
                return kind;
            }
        }

        return ToolFailureKind.Other;
    }

    /// <summary>What to do instead, for a failure of <paramref name="kind"/>; empty for <see cref="ToolFailureKind.Other"/>.</summary>
    public static string FailureAdvice(ToolFailureKind kind)
        => kind switch
        {
            ToolFailureKind.TooLarge => "The tool call was too large, or its arguments were cut off and are not valid JSON. Do not send a whole file in one call: make the change in several smaller calls, a few dozen lines each, or create the file in parts.",
            ToolFailureKind.TextNotFound => "The text to replace is not in the file exactly as you wrote it. Read the file again, since it may have changed, and copy the text to replace exactly, including spaces and line breaks.",
            ToolFailureKind.TextNotUnique => "The text to replace occurs more than once in the file. Include a few more surrounding lines so it matches only once.",
            ToolFailureKind.FileExists => "That file already exists. To change part of it, give the exact text to replace; to rewrite it, edit it in parts.",
            ToolFailureKind.PathNotFound => "That path does not exist. List the folder first and check the exact path and spelling before using it.",
            ToolFailureKind.TooSlow => "The command or search took too long and was stopped. Narrow it: search one folder or one file pattern rather than everything, or split the command into shorter steps.",
            ToolFailureKind.PlanMode => "You are in plan mode, where changes are blocked. Do not retry: tell the person what you would change and ask them to switch to act mode.",
            _ => string.Empty,
        };

    /// <summary>Two failures in a row of the same known kind get a note, before the general three.</summary>
    public const int SameKindFailureNoteAt = 2;

    /// <summary>True when the trailing failures (newest first) call for a note.</summary>
    public static bool FailuresNeedNote(IReadOnlyList<string> failures)
    {
        if (failures.Count >= FailedToolRunNoteAt)
        {
            return true;
        }

        if (failures.Count < SameKindFailureNoteAt)
        {
            return false;
        }

        var kind = ClassifyToolFailure(failures[0]);
        return kind != ToolFailureKind.Other && failures.Take(SameKindFailureNoteAt).All(f => ClassifyToolFailure(f) == kind);
    }

    /// <summary>
    /// A tool result that reports failure. Cline (OpenAI Compatible) sends each result as the JSON of
    /// its result list — <c>[{"query":…,"result":…,"error":…,"success":false}]</c> — and a plain
    /// error as its text or <c>{"error":…}</c>. A list counts as failed only when no entry succeeded.
    /// </summary>
    public static bool IsFailedToolResult(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        var compact = trimmed.Replace("\": ", "\":", StringComparison.Ordinal);
        if (compact.Contains("\"success\":false", StringComparison.Ordinal))
        {
            return !compact.Contains("\"success\":true", StringComparison.Ordinal);
        }

        return compact.StartsWith("{\"error\":", StringComparison.Ordinal)
            || trimmed.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("[ERROR]", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("tool_execution_failed", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// How many times in a row the latest tool command was issued (1 = not repeated), each in a
    /// separate assistant turn. Commands that normally repeat for good reason — tests, builds,
    /// python runs, reads and anything naming a file path — count only when their results are
    /// identical too: the same call with the same answer is no new information, whatever the
    /// tool. Seen: the model ran one python listing five times with the same output and Cline
    /// stopped the task, while the old blanket exemption kept AI-FluxMux silent.
    /// </summary>
    public static int CountRepeatedToolCommand(JsonObject payload, out string command)
    {
        command = string.Empty;
        var calls = CollectToolFingerprintsInOrder(payload);
        if (calls.Count == 0)
        {
            return 0;
        }

        // The person has written since the run: they have already stepped in, so it is no longer
        // a run "in a row". Counted anyway, a resumed chat whose kept tail ended in three repeats
        // paused the person's own "Stop, just reply OK" to ask them to steer (26 Nov, Hail Mary
        // test). A repeat after their message starts a new run and is caught as usual.
        if (payload["messages"] is JsonArray all
            && all.OfType<JsonObject>().Skip(calls[^1].Message + 1).Any(m =>
                Str(m, "role").Equals("user", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(ContextEngine.ConversationText.HumanPart(MessageText(m)))))
        {
            return 0;
        }

        var run = RepeatRunMessages(payload, calls);
        if (run.Count >= 2)
        {
            command = calls[^1].Fingerprint;
        }

        return run.Count;
    }

    // The assistant messages of the trailing run of identical calls, newest first.
    // A call is a repeat only when the WHOLE call matches (name and every argument), not just its
    // fingerprint: an edit's fingerprint is "edit <path>", and Harness answers every successful
    // edit with the same "has been updated successfully" line, so three different edits to one
    // file read as the same command run three times and paused the turn (24 Nov, fantasy-rpg).
    private static List<int> RepeatRunMessages(JsonObject payload, List<(string Fingerprint, string Exact, int Message)> calls)
    {
        var run = new List<int>();
        if (calls.Count == 0 || payload["messages"] is not JsonArray messages)
        {
            return run;
        }

        var objects = messages.OfType<JsonObject>().ToList();
        var (last, lastExact, lastMessage) = calls[^1];
        var needSameResult = IsClosedLoopFingerprint(last);
        var lastResult = needSameResult ? ResultTextAfter(objects, lastMessage) : null;
        run.Add(lastMessage);
        for (var i = calls.Count - 2; i >= 0; i--)
        {
            var (_, exact, message) = calls[i];
            if (message == run[^1])
            {
                continue; // another call in the same assistant message
            }

            if (!string.Equals(exact, lastExact, StringComparison.Ordinal)
                || (needSameResult && !string.Equals(ResultTextAfter(objects, message), lastResult, StringComparison.Ordinal)))
            {
                break;
            }

            run.Add(message);
        }

        return run;
    }

    // The tool results that answer the assistant message at `index` (the messages right after it).
    private static string ResultTextAfter(List<JsonObject> objects, int index)
    {
        var sb = new StringBuilder();
        for (var j = index + 1; j < objects.Count && LocalToolResultClearing.IsToolResult(objects[j]); j++)
        {
            sb.Append(MessageText(objects[j])).Append('');
        }

        return sb.ToString();
    }

    /// <summary>
    /// In the forwarded pack, keeps only the first of a run of identical tool calls (and its
    /// result) and drops the later repeats. Measured: with seven identical attempts in the chat
    /// the model ignored a note and repeated an eighth time — the run itself is the strongest
    /// example in its context. One attempt plus the note (which states the count) reads as a dead
    /// end instead. An assistant message that also made other calls is left alone, so no call is
    /// ever separated from its result. The Client app still has every attempt. Returns the
    /// number of attempts dropped. Uses the same run as <see cref="CountRepeatedToolCommand"/>.
    /// </summary>
    public static int CollapseRepeatedToolRun(JsonObject payload)
    {
        if (payload["messages"] is not JsonArray messages)
        {
            return 0;
        }

        var calls = CollectToolFingerprintsInOrder(payload);
        var runMessages = RepeatRunMessages(payload, calls);
        if (runMessages.Count < 2)
        {
            return 0;
        }

        var callsPerMessage = calls.GroupBy(c => c.Message).ToDictionary(g => g.Key, g => g.Count());
        var objects = messages.OfType<JsonObject>().ToList();
        var drop = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        // runMessages is newest first; keep the oldest (the first attempt).
        foreach (var index in runMessages.Take(runMessages.Count - 1))
        {
            if (callsPerMessage.GetValueOrDefault(index) != 1 || index >= objects.Count)
            {
                continue;
            }

            drop.Add(objects[index]);
            for (var j = index + 1; j < objects.Count && LocalToolResultClearing.IsToolResult(objects[j]); j++)
            {
                drop.Add(objects[j]);
            }
        }

        if (drop.Count == 0)
        {
            return 0;
        }

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is JsonObject obj && drop.Contains(obj))
            {
                messages.RemoveAt(i);
            }
        }

        return drop.Count(o => Str(o, "role").Equals("assistant", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Appends <paramref name="note"/> to the newest message (the latest tool result), which is
    /// the only place an addition leaves llama-server's cached prompt untouched. Returns false
    /// when the payload has no messages or the note is already there.
    /// </summary>
    public static bool AppendNoteToNewestMessage(JsonObject payload, string note)
    {
        if (payload["messages"] is not JsonArray messages
            || messages.Count == 0
            || messages[^1] is not JsonObject newest)
        {
            return false;
        }

        if (MessageText(newest).Contains(note, StringComparison.Ordinal))
        {
            return false;
        }

        switch (newest["content"])
        {
            case JsonArray parts:
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = note });
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                newest["content"] = string.IsNullOrEmpty(text) ? note : text + "\n\n" + note;
                break;
            default:
                newest["content"] = note;
                break;
        }

        return true;
    }

    // Fingerprint names the call for logs and notes; Exact is the whole call, for repeat matching.
    private static List<(string Fingerprint, string Exact, int Message)> CollectToolFingerprintsInOrder(JsonObject payload)
    {
        var found = new List<(string, string, int)>();
        if (payload["messages"] is not JsonArray messages)
        {
            return found;
        }

        var index = 0;
        foreach (var msg in messages.OfType<JsonObject>())
        {
            if (Str(msg, "role").Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                var foundCalls = false;
                if (msg["tool_calls"] is JsonArray calls)
                {
                    foreach (var node in calls.OfType<JsonObject>())
                    {
                        var fingerprint = FingerprintToolCall(node);
                        if (!string.IsNullOrWhiteSpace(fingerprint))
                        {
                            found.Add((fingerprint, ExactToolCall(node, fingerprint), index));
                            foundCalls = true;
                        }
                    }
                }

                if (!foundCalls)
                {
                    foreach (var fingerprint in FingerprintXmlToolCalls(MessageText(msg)))
                    {
                        found.Add((fingerprint, fingerprint, index));
                    }
                }
            }

            index++;
        }

        return found;
    }

    public static bool HasRepeatedToolCommand(JsonObject payload, out string command)
    {
        command = string.Empty;
        if (payload["messages"] is not JsonArray messages)
        {
            return false;
        }

        string? last = null;
        string? previous = null;
        var lastMessage = -1;
        var previousMessage = -1;
        var index = 0;
        foreach (var msg in messages.OfType<JsonObject>())
        {
            if (!Str(msg, "role").Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }

            var foundCalls = false;
            if (msg["tool_calls"] is JsonArray calls)
            {
                foreach (var node in calls.OfType<JsonObject>())
                {
                    var fingerprint = FingerprintToolCall(node);
                    if (string.IsNullOrWhiteSpace(fingerprint))
                    {
                        continue;
                    }

                    previous = last;
                    previousMessage = lastMessage;
                    last = fingerprint;
                    lastMessage = index;
                    foundCalls = true;
                }
            }

            if (!foundCalls)
            {
                foreach (var fingerprint in FingerprintXmlToolCalls(MessageText(msg)))
                {
                    previous = last;
                    previousMessage = lastMessage;
                    last = fingerprint;
                    lastMessage = index;
                }
            }

            index++;
        }

        if (last is null
            || previous is null
            || lastMessage == previousMessage
            || !string.Equals(last, previous, StringComparison.Ordinal)
            || IsClosedLoopFingerprint(last))
        {
            return false;
        }

        command = last;
        return true;
    }

    public static IReadOnlyList<string> CollectRecentToolFingerprints(JsonObject payload, int max)
    {
        var fingerprints = new List<string>();
        if (max < 1 || payload["messages"] is not JsonArray messages)
        {
            return fingerprints;
        }

        for (var i = messages.Count - 1; i >= 0 && fingerprints.Count < max; i--)
        {
            if (messages[i] is not JsonObject msg
                || !Str(msg, "role").Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var found = false;
            if (msg["tool_calls"] is JsonArray calls)
            {
                foreach (var node in calls.OfType<JsonObject>().Reverse())
                {
                    var fingerprint = FingerprintToolCall(node);
                    if (string.IsNullOrWhiteSpace(fingerprint))
                    {
                        continue;
                    }

                    fingerprints.Add(fingerprint);
                    found = true;
                    if (fingerprints.Count >= max)
                    {
                        break;
                    }
                }
            }

            if (!found)
            {
                foreach (var fingerprint in FingerprintXmlToolCalls(MessageText(msg)).Reverse())
                {
                    if (string.IsNullOrWhiteSpace(fingerprint))
                    {
                        continue;
                    }

                    fingerprints.Add(fingerprint);
                    if (fingerprints.Count >= max)
                    {
                        break;
                    }
                }
            }
        }

        return fingerprints;
    }

    public static bool RecentToolsAreClosedLoop(JsonObject payload, int lookback = 6)
    {
        var fingerprints = CollectRecentToolFingerprints(payload, lookback);

        if (fingerprints.Count == 0)
        {
            return false;
        }

        var closed = 0;
        var mutated = 0;
        foreach (var fingerprint in fingerprints)
        {
            if (IsClosedLoopFingerprint(fingerprint))
            {
                closed++;
            }

            if (IsFileMutatingFingerprint(fingerprint))
            {
                mutated++;
            }
        }

        // Screenshots next to file edits, reads, or a project run/test
        // are still that loop. Screenshot-only or echo-only is not.
        if (mutated == 0
            && !fingerprints.Any(IsClosedLoopShellFingerprint)
            && !fingerprints.Any(IsFileReadOrSearchFingerprint))
        {
            return false;
        }

        return closed * 2 > fingerprints.Count;
    }

    /// <summary>
    /// Screenshot / browser with no project file or run/test. Halt this
    /// before omit ever reaches the mill count, or the Client app has
    /// already milled. A python/test/build is useful work, not this mill.
    /// Eight looks after a file read is still discovery, not that mill.
    /// </summary>
    public static bool IsObserveOnlyFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)
            || IsFileMutatingFingerprint(text)
            || IsClosedLoopShellFingerprint(text))
        {
            return false;
        }

        var space = text.IndexOf(' ');
        var name = space < 0 ? text : text[..space];
        if (IsFileReadOrSearchTool(name))
        {
            return false;
        }

        return LocalSessionArtifactPolicy.IsObservationToolName(name);
    }

    public static int CountRecentObserveOnlyTools(JsonObject payload, int lookback)
    {
        if (lookback < 1)
        {
            return 0;
        }

        return CollectRecentToolFingerprints(payload, lookback).Count(IsObserveOnlyFingerprint);
    }

    public static int CountForwardedImages(JsonObject payload)
    {
        if (payload is null)
        {
            return 0;
        }

        var count = 0;
        if (payload["images"] is JsonArray top)
        {
            count += top.Count;
        }

        if (payload["messages"] is not JsonArray messages)
        {
            return count;
        }

        foreach (var msg in messages.OfType<JsonObject>())
        {
            if (MessageHasPictures(msg))
            {
                count += CountImagesInNode(msg["content"]);
            }
        }

        return count;
    }

    private static int CountImagesInNode(JsonNode? node)
    {
        if (node is JsonArray parts)
        {
            var n = 0;
            foreach (var part in parts.OfType<JsonObject>())
            {
                var type = part["type"]?.ToString() ?? string.Empty;
                if (type.Equals("image_url", StringComparison.OrdinalIgnoreCase)
                    || type.Equals("image", StringComparison.OrdinalIgnoreCase)
                    || part["image_url"] is not null)
                {
                    n++;
                }
            }

            return n;
        }

        return NodeHasImage(node) ? 1 : 0;
    }

    public static bool RecentToolsAreObserveOnlyMill(JsonObject payload, int minCount)
    {
        if (minCount < 1)
        {
            return false;
        }

        var fingerprints = CollectRecentToolFingerprints(payload, minCount);
        if (fingerprints.Count < minCount || !fingerprints.All(IsObserveOnlyFingerprint))
        {
            return false;
        }

        var discoveryLookback = Math.Max(minCount * 2, minCount);
        var recent = CollectRecentToolFingerprints(payload, discoveryLookback);
        if (recent.Any(IsFileReadOrSearchFingerprint))
        {
            return false;
        }

        // Eight different python/run looks are investigation. The same
        // screenshot or the same run again is the mill.
        return RecentFingerprintsAreRepeatMill(fingerprints);
    }

    /// <summary>
    /// The same command (or only two) kept coming back. Distinct tools
    /// are a normal search, not this mill.
    /// </summary>
    public static bool RecentToolsAreRepeatMill(JsonObject payload, int lookback)
    {
        var fingerprints = CollectRecentToolFingerprints(payload, lookback);
        if (fingerprints.Any(IsFileMutatingFingerprint)
            || fingerprints.Any(IsFileReadOrSearchFingerprint)
            || fingerprints.Any(IsClosedLoopShellFingerprint))
        {
            return false;
        }

        // Re-reading or running the project is investigation. The mill is
        // the same screenshot or the same echo/dir coming back.
        var millable = fingerprints
            .Where(item => !IsFileReadOrSearchFingerprint(item))
            .ToList();
        if (millable.Count < RepeatMillSameCount)
        {
            return false;
        }

        return RecentFingerprintsAreRepeatMill(millable);
    }

    /// <summary>
    /// Cline often re-reads the same one or two files after a long
    /// search, including the next chunk when a read was truncated.
    /// That is still investigation, not an echo mill.
    /// </summary>
    public static bool RecentToolsAreFileReadInvestigation(JsonObject payload, int lookback = 6)
    {
        var fingerprints = CollectRecentToolFingerprints(payload, lookback);
        if (fingerprints.Count == 0)
        {
            return false;
        }

        var reads = fingerprints.Count(IsFileReadOrSearchFingerprint);
        return reads * 2 >= fingerprints.Count;
    }

    public static bool RecentToolsAreDiverseInvestigation(JsonObject payload, int lookback)
    {
        var fingerprints = CollectRecentToolFingerprints(payload, lookback);
        if (fingerprints.Count == 0 || RecentFingerprintsAreRepeatMill(fingerprints))
        {
            return false;
        }

        var useful = fingerprints
            .Where(item => IsClosedLoopFingerprint(item)
                           || IsFileReadOrSearchFingerprint(item)
                           || IsShellReadFingerprint(item))
            .ToList();
        return useful.Count * 2 >= fingerprints.Count
               && useful.Distinct(StringComparer.Ordinal).Count() >= 3;
    }

    public const int RepeatMillMaxUnique = 2;
    public const int RepeatMillSameCount = 3;

    private static bool RecentFingerprintsAreRepeatMill(IReadOnlyList<string> fingerprints)
    {
        if (fingerprints.Count < RepeatMillSameCount)
        {
            return false;
        }

        var groups = fingerprints
            .GroupBy(item => item, StringComparer.Ordinal)
            .Select(group => group.Count())
            .ToList();
        if (groups.Any(count => count >= RepeatMillSameCount))
        {
            return true;
        }

        return fingerprints.Count >= RepeatMillSameCount
               && groups.Count <= RepeatMillMaxUnique
               && fingerprints.Count >= groups.Count * RepeatMillSameCount;
    }

    public static bool IsClosedLoopFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var space = text.IndexOf(' ');
        var name = space < 0 ? text : text[..space];
        if (IsFileEditOrReadTool(name)
            || LocalSessionArtifactPolicy.IsObservationToolName(name)
            || LooksLikeFilePathFingerprint(text))
        {
            return true;
        }

        return LooksLikeClosedLoopShell(text);
    }

    public static bool IsClosedLoopShellFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? string.Empty).Trim();
        return !string.IsNullOrWhiteSpace(text)
               && !IsFileMutatingFingerprint(text)
               && LooksLikeClosedLoopShell(text);
    }

    /// <summary>
    /// A file write or patch. Screenshots, reads, and python/test runs do
    /// not count — those can repeat while the project files stay the same.
    /// </summary>
    public static bool IsFileMutatingFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text) || LooksLikeClosedLoopShell(text))
        {
            return false;
        }

        var space = text.IndexOf(' ');
        var name = space < 0 ? text : text[..space];
        if (IsFileReadOrSearchTool(name)
            || LocalSessionArtifactPolicy.IsObservationToolName(name))
        {
            return false;
        }

        if (IsFileMutatingTool(name))
        {
            return true;
        }

        if (!LooksLikeFilePathFingerprint(text))
        {
            return false;
        }

        var path = text[(space + 1)..];
        return LocalSessionArtifactPolicy.IsSourcePath(path)
            && !LocalSessionArtifactPolicy.IsImagePath(path);
    }

    // "edit C:\...\car_racing.py" is a debug loop even when the Client app
    // uses a tool name that is not on the Cline list.
    private static bool LooksLikeFilePathFingerprint(string fingerprint)
    {
        var space = fingerprint.IndexOf(' ');
        if (space < 0)
        {
            return false;
        }

        var path = fingerprint[(space + 1)..];
        return path.Contains('\\') || path.Contains('/');
    }

    private static bool IsFileEditOrReadTool(string name)
        => IsFileMutatingTool(name) || IsFileReadOrSearchTool(name);

    private static bool IsFileMutatingTool(string name)
        => name.Equals("write", StringComparison.OrdinalIgnoreCase)
           || name.Equals("write_to_file", StringComparison.OrdinalIgnoreCase)
           || name.Equals("write_file", StringComparison.OrdinalIgnoreCase)
           || name.Equals("create_file", StringComparison.OrdinalIgnoreCase)
           || name.Equals("edit", StringComparison.OrdinalIgnoreCase)
           || name.Equals("replace_in_file", StringComparison.OrdinalIgnoreCase)
           || name.Equals("search_replace", StringComparison.OrdinalIgnoreCase)
           || name.Equals("str_replace", StringComparison.OrdinalIgnoreCase)
           || name.Equals("multi_edit", StringComparison.OrdinalIgnoreCase)
           || name.Equals("apply_diff", StringComparison.OrdinalIgnoreCase)
           || name.Equals("apply_patch", StringComparison.OrdinalIgnoreCase);

    private static bool IsFileReadOrSearchFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var space = text.IndexOf(' ');
        var name = space < 0 ? text : text[..space];
        return IsFileReadOrSearchTool(name);
    }

    private static bool IsFileReadOrSearchTool(string name)
        => name.Equals("read", StringComparison.OrdinalIgnoreCase)
           || name.Equals("read_file", StringComparison.OrdinalIgnoreCase)
           || name.Equals("readFile", StringComparison.OrdinalIgnoreCase)
           || name.Equals("readAll", StringComparison.OrdinalIgnoreCase)
           || name.Equals("readRelated", StringComparison.OrdinalIgnoreCase)
           || name.Equals("readBytes", StringComparison.OrdinalIgnoreCase)
           || name.Equals("list_files", StringComparison.OrdinalIgnoreCase)
           || name.Equals("list_dir", StringComparison.OrdinalIgnoreCase)
           || name.Equals("glob", StringComparison.OrdinalIgnoreCase)
           || name.Equals("search_files", StringComparison.OrdinalIgnoreCase)
           || name.Equals("grep", StringComparison.OrdinalIgnoreCase)
           || name.Equals("codebase_search", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ShellReadCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "cat", "type", "head", "tail", "less", "more", "ls", "dir", "tree", "find", "grep", "rg", "findstr",
        "wc", "stat", "file", "sort", "uniq", "cut", "nl", "pwd", "cd",
        "get-content", "gc", "get-childitem", "gci", "select-string", "sls", "get-item", "gi",
        "select-object", "where-object", "measure-object", "format-table", "format-list", "test-path",
    };

    private static readonly HashSet<string> GitReadVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "log", "diff", "show", "blame", "grep", "ls-files", "branch", "rev-parse",
    };

    /// <summary>
    /// A shell command that only reads the project: <c>cat</c>/<c>type</c>, <c>ls</c>/<c>dir</c>,
    /// <c>grep</c>/<c>rg</c>, <c>git status</c>/<c>log</c>/<c>diff</c> and their PowerShell
    /// equivalents, alone or joined with <c>&amp;&amp;</c>, <c>;</c> or pipes. Harness and Cline
    /// often read files through their shell tool rather than a read tool; without this, a
    /// varied look round the project counted as "not a read/edit/search loop" and Mill check
    /// paused it (live test 25 Nov). Any redirection (<c>&gt;</c>) or other command makes it not a
    /// read. Used only to recognise varied investigation — the same read coming back is still an
    /// echo mill, so <see cref="RecentToolsAreRepeatMill"/> does not use it.
    /// </summary>
    public static bool IsShellReadFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? string.Empty).Trim();
        if (text.Length == 0
            || text.Contains('>')
            || text.Contains('`')
            || text.Contains(" -exec", StringComparison.OrdinalIgnoreCase)
            || text.Contains(" -delete", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = Regex.Split(text, @"\s*(?:&&|\|\||;|\|)\s*");
        var sawRead = false;
        foreach (var segment in segments)
        {
            var words = segment.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            var verb = words[0].Trim('&', '(', ')');
            if (verb.Equals("git", StringComparison.OrdinalIgnoreCase))
            {
                if (words.Length < 2 || !GitReadVerbs.Contains(words[1]))
                {
                    return false;
                }
            }
            else if (!ShellReadCommands.Contains(verb))
            {
                return false;
            }

            sawRead |= !verb.Equals("cd", StringComparison.OrdinalIgnoreCase)
                       && !verb.Equals("pwd", StringComparison.OrdinalIgnoreCase);
        }

        return sawRead;
    }

    private static bool LooksLikeClosedLoopShell(string command)
        => command.Contains("test", StringComparison.OrdinalIgnoreCase)
           || command.Contains("pytest", StringComparison.OrdinalIgnoreCase)
           || command.Contains("jest", StringComparison.OrdinalIgnoreCase)
           || command.Contains("vitest", StringComparison.OrdinalIgnoreCase)
           || command.Contains("playwright", StringComparison.OrdinalIgnoreCase)
           || command.Contains("cypress", StringComparison.OrdinalIgnoreCase)
           || command.Contains("spec", StringComparison.OrdinalIgnoreCase)
           || command.Contains("lint", StringComparison.OrdinalIgnoreCase)
           || command.Contains("build", StringComparison.OrdinalIgnoreCase)
           || command.Contains("msbuild", StringComparison.OrdinalIgnoreCase)
           || command.Contains("python", StringComparison.OrdinalIgnoreCase)
           || command.Contains("dotnet run", StringComparison.OrdinalIgnoreCase)
           || command.Contains("npm start", StringComparison.OrdinalIgnoreCase)
           || command.Contains("npm run", StringComparison.OrdinalIgnoreCase);

    public static bool PayloadLooksLikePatchOrPlan(JsonObject payload)
    {
        var user = LastUserText(payload).ToLowerInvariant();
        if (user.Length == 0)
        {
            return false;
        }

        return user.Contains("```diff")
            || user.Contains("@@ ")
            || user.Contains("run_command")
            || user.Contains("apply_patch")
            || user.Contains("write_to_file")
            || user.Contains("replace_in_file")
            || user.Contains("search_replace")
            || user.Contains("--- a/")
            || user.Contains("+++ b/");
    }

    public static string LastUserText(JsonObject payload)
    {
        var lastUser = LastUserMessage(payload);
        if (lastUser is not null)
        {
            return lastUser["content"]?.ToString() ?? string.Empty;
        }

        return payload["prompt"]?.ToString() ?? string.Empty;
    }

    private static JsonObject? LastRealUserMessage(JsonObject payload)
    {
        if (payload["messages"] is not JsonArray messages)
        {
            return null;
        }

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject msg)
            {
                continue;
            }

            if (!Str(msg, "role").Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (LocalToolResultClearing.IsToolResult(msg))
            {
                continue;
            }

            return msg;
        }

        return null;
    }

    private static void AppendPictureDropNote(JsonObject? message)
    {
        if (message is null)
        {
            return;
        }

        var note = PictureDropNote;
        if (message["content"] is JsonArray parts)
        {
            foreach (var part in parts.OfType<JsonObject>())
            {
                if (string.Equals(part["text"]?.ToString(), note, StringComparison.Ordinal))
                {
                    return;
                }
            }

            parts.Add(new JsonObject { ["type"] = "text", ["text"] = note });
            return;
        }

        var text = message["content"]?.ToString() ?? string.Empty;
        if (text.Contains(note, StringComparison.Ordinal))
        {
            return;
        }

        message["content"] = string.IsNullOrWhiteSpace(text) ? note : text.TrimEnd() + "\n" + note;
    }

    private static JsonObject? LastUserMessage(JsonObject payload)
    {
        if (payload["messages"] is not JsonArray messages)
        {
            return null;
        }

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject msg)
            {
                continue;
            }

            if (Str(msg, "role").Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                return msg;
            }
        }

        return null;
    }

    private static void TrimImageList(JsonArray images, int maxImages, ref int kept, ref int dropped)
    {
        var keptItems = new JsonNode?[images.Count];
        for (var i = images.Count - 1; i >= 0; i--)
        {
            var item = images[i];
            if (item is not null && NodeHasImage(item))
            {
                if (kept < maxImages)
                {
                    kept++;
                    keptItems[i] = item.DeepClone();
                }
                else
                {
                    dropped++;
                }
            }
            else
            {
                keptItems[i] = item?.DeepClone();
            }
        }

        images.Clear();
        foreach (var item in keptItems)
        {
            if (item is not null)
            {
                images.Add(item);
            }
        }
    }

    private static JsonNode? TrimImagesFromNode(JsonNode? node, int maxImages, ref int kept, ref int dropped)
    {
        if (node is JsonArray items)
        {
            var keptParts = new JsonNode?[items.Count];
            for (var i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                if (item is JsonObject part && PartIsImage(part))
                {
                    if (kept < maxImages)
                    {
                        kept++;
                        keptParts[i] = part.DeepClone();
                    }
                    else
                    {
                        dropped++;
                        keptParts[i] = new JsonObject { ["type"] = "text", ["text"] = PictureOmittedMark };
                    }
                }
                else
                {
                    keptParts[i] = TrimImagesFromNode(item, maxImages, ref kept, ref dropped);
                }
            }

            var result = new JsonArray();
            foreach (var part in keptParts)
            {
                if (part is not null)
                {
                    result.Add(part);
                }
            }

            if (result.Count == 0)
            {
                result.Add(new JsonObject { ["type"] = "text", ["text"] = PictureOmittedMark });
            }

            return result;
        }

        if (node is JsonObject obj && PartIsImage(obj))
        {
            if (kept < maxImages)
            {
                kept++;
                return obj.DeepClone();
            }

            dropped++;
            return "[picture omitted]";
        }

        if (node is JsonValue value)
        {
            var text = value.ToString() ?? string.Empty;
            if (!ImageUrlInTextRegex.IsMatch(text))
            {
                return node;
            }

            var matches = ImageUrlInTextRegex.Matches(text);
            if (kept + matches.Count <= maxImages)
            {
                kept += matches.Count;
                return node;
            }

            var dropCount = matches.Count - Math.Max(0, maxImages - kept);
            var trimmed = text;
            for (var i = 0; i < dropCount; i++)
            {
                trimmed = ImageUrlInTextRegex.Replace(trimmed, "[picture omitted]", 1);
                dropped++;
            }

            kept += matches.Count - dropCount;
            return trimmed;
        }

        return node?.DeepClone();
    }

    private static JsonNode? StripImagesFromNode(JsonNode? node)
    {
        if (node is JsonArray items)
        {
            var kept = new JsonArray();
            foreach (var item in items)
            {
                if (item is JsonObject part && PartIsImage(part))
                {
                    continue;
                }

                kept.Add(item?.DeepClone());
            }

            if (kept.Count == 0)
            {
                kept.Add(new JsonObject { ["type"] = "text", ["text"] = "[picture omitted]" });
            }

            return kept;
        }

        if (node is JsonObject obj && PartIsImage(obj))
        {
            return "[picture omitted]";
        }

        if (node is JsonValue value)
        {
            var text = value.ToString() ?? string.Empty;
            if (ImageUrlInTextRegex.IsMatch(text))
            {
                return ImageUrlInTextRegex.Replace(text, "[picture omitted]");
            }
        }

        return node?.DeepClone();
    }

    // The whole call: name plus the full argument text. A shell call keeps its command fingerprint,
    // which is already the whole command.
    private static string ExactToolCall(JsonObject call, string fingerprint)
    {
        var name = (call["function"]?["name"]?.ToString() ?? call["name"]?.ToString() ?? string.Empty).Trim();
        if (IsShellTool(name))
        {
            return fingerprint;
        }

        var args = (call["function"]?["arguments"] ?? call["arguments"])?.ToString() ?? string.Empty;
        return name + " " + CollapseWhitespace(args);
    }

    private static string FingerprintToolCall(JsonObject call)
    {
        var name = (call["function"]?["name"]?.ToString()
            ?? call["name"]?.ToString()
            ?? string.Empty).Trim();
        var argsNode = call["function"]?["arguments"] ?? call["arguments"];
        if (IsShellTool(name))
        {
            var command = ReadShellCommand(argsNode);
            if (!string.IsNullOrWhiteSpace(command))
            {
                return CollapseWhitespace(command);
            }
        }

        var path = FirstNonEmpty(
            ReadJsonArg(argsNode, "path"),
            ReadJsonArg(argsNode, "file_path"),
            ReadJsonArg(argsNode, "file"),
            ReadJsonArg(argsNode, "target"),
            ReadJsonArg(argsNode, "target_file"));
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
        {
            return CollapseWhitespace(name + " " + path);
        }

        if (LocalSessionArtifactPolicy.IsObservationToolName(name))
        {
            return name;
        }

        var args = argsNode?.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(args) || args == "{}")
        {
            return string.Empty;
        }

        return CollapseWhitespace(name + " " + args);
    }

    public static IEnumerable<string> ListXmlShellCommands(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (Match match in XmlShellCommandRegex.Matches(text))
        {
            var command = CollapseWhitespace(match.Groups["cmd"].Value);
            if (!string.IsNullOrWhiteSpace(command))
            {
                yield return command;
            }
        }
    }

    private static IEnumerable<string> FingerprintXmlToolCalls(string text)
    {
        foreach (var command in ListXmlShellCommands(text))
        {
            yield return command;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (Match match in XmlFileToolRegex.Matches(text))
        {
            var name = match.Groups["tag"].Value.Trim();
            var path = CollapseWhitespace(match.Groups["path"].Value);
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
            {
                yield return CollapseWhitespace(name + " " + path);
            }
        }

        // XML-style tool calls: <function=name><parameter=key>value</parameter></function>
        foreach (Match match in XmlFunctionCallRegex.Matches(text))
        {
            var name = match.Groups["name"].Value.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var body = match.Groups["body"].Value;
            var paramList = new List<string>();
            foreach (Match paramMatch in XmlParameterRegex.Matches(body))
            {
                var key = paramMatch.Groups["key"].Value.Trim();
                var value = CollapseWhitespace(paramMatch.Groups["value"].Value);
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                {
                    paramList.Add(key + "=" + value);
                }
            }

            // Also try the no-equals format: <parameter>key</parameter>value
            if (paramList.Count == 0)
            {
                foreach (Match paramMatch in XmlParameterNoEqualsRegex.Matches(body))
                {
                    var key = paramMatch.Groups["key"].Value.Trim();
                    var value = CollapseWhitespace(paramMatch.Groups["value"].Value);
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                    {
                        paramList.Add(key + "=" + value);
                    }
                }
            }

            if (paramList.Count > 0)
            {
                yield return CollapseWhitespace(name + " " + string.Join(" ", paramList));
            }
            else
            {
                yield return name;
            }
        }

        // XML-style tool calls: <tool_calls><tool><tool_name>name</tool_name><parameter>key</parameter>value</tool></tool_calls>
        foreach (Match blockMatch in ToolCallsBlockRegex.Matches(text))
        {
            var blockBody = blockMatch.Groups["body"].Value;
            foreach (Match toolMatch in ToolBlockRegex.Matches(blockBody))
            {
                var toolBody = toolMatch.Groups["body"].Value;
                var nameMatch = ToolNameRegex.Match(toolBody);
                if (!nameMatch.Success)
                {
                    continue;
                }

                var name = nameMatch.Groups["name"].Value.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var paramList = new List<string>();
                foreach (Match paramMatch in ToolParameterRegex.Matches(toolBody))
                {
                    var key = paramMatch.Groups["key"].Value.Trim();
                    var value = CollapseWhitespace(paramMatch.Groups["value"].Value);
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                    {
                        paramList.Add(key + "=" + value);
                    }
                }

                if (paramList.Count > 0)
                {
                    yield return CollapseWhitespace(name + " " + string.Join(" ", paramList));
                }
                else
                {
                    yield return name;
                }
            }
        }
    }

    private static string ReadJsonArg(JsonNode? args, string key)
    {
        if (args is JsonObject obj)
        {
            return obj[key]?.ToString() ?? string.Empty;
        }

        var text = args?.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject parsed)
            {
                return parsed[key]?.ToString() ?? string.Empty;
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return string.Empty;
    }

    private static bool IsShellTool(string name)
    {
        var value = (name ?? string.Empty).Trim();
        return value.Equals("execute_command", StringComparison.OrdinalIgnoreCase)
            || value.Equals("run_command", StringComparison.OrdinalIgnoreCase)
            || value.Equals("shell", StringComparison.OrdinalIgnoreCase)
            || value.Equals("bash", StringComparison.OrdinalIgnoreCase)
            || value.Equals("command", StringComparison.OrdinalIgnoreCase)
            || value.Equals("run_terminal_cmd", StringComparison.OrdinalIgnoreCase)
            || value.Equals("terminal", StringComparison.OrdinalIgnoreCase)
            || value.Equals("powershell", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadShellCommand(JsonNode? args)
    {
        if (args is null)
        {
            return string.Empty;
        }

        if (args is JsonObject obj)
        {
            return FirstNonEmpty(
                obj["command"]?.ToString(),
                obj["cmd"]?.ToString(),
                obj["input"]?.ToString());
        }

        var text = args.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject parsed)
            {
                return FirstNonEmpty(
                    parsed["command"]?.ToString(),
                    parsed["cmd"]?.ToString(),
                    parsed["input"]?.ToString());
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return string.Empty;
    }

    private static string MessageText(JsonObject msg)
    {
        var content = msg["content"];
        if (content is JsonArray parts)
        {
            var chunks = new List<string>();
            foreach (var part in parts.OfType<JsonObject>())
            {
                var text = part["text"]?.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    chunks.Add(text);
                }
            }

            if (chunks.Count > 0)
            {
                return string.Join("\n", chunks);
            }
        }

        return content?.ToString() ?? string.Empty;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static string CollapseWhitespace(string text)
        => string.Join(" ", (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool MessageHasPictures(JsonObject msg)
    {
        var role = Str(msg, "role");
        if (!MessageRoleCanCarryPictures(role))
        {
            return false;
        }

        return MessageRoleMayHaveInlineImageUrls(role)
            ? NodeHasImage(msg["content"])
            : NodeHasStructuredImage(msg["content"]);
    }

    private static bool NodeHasStructuredImage(JsonNode? node)
    {
        if (node is JsonObject part && PartIsImage(part))
        {
            return true;
        }

        if (node is JsonArray items)
        {
            foreach (var item in items)
            {
                if (NodeHasStructuredImage(item))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool PartIsImage(JsonObject part)
    {
        var type = Str(part, "type").ToLowerInvariant();
        if (type.Contains("image")
            || part["image_url"] is not null
            || part["image"] is not null
            || part["input_image"] is not null)
        {
            return true;
        }

        if (part["source"] is JsonObject source)
        {
            var media = Str(source, "media_type");
            if (string.IsNullOrEmpty(media))
            {
                media = Str(source, "mediaType");
            }

            return media.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool NodeHasImage(JsonNode? node)
    {
        if (node is null)
        {
            return false;
        }

        if (node is JsonValue value)
        {
            var text = value.ToString() ?? string.Empty;
            return ImageUrlInTextRegex.IsMatch(text);
        }

        if (node is JsonObject part)
        {
            var type = Str(part, "type").ToLowerInvariant();
            if (type.Contains("image") || part["image_url"] is not null || part["image"] is not null || part["input_image"] is not null)
            {
                return true;
            }

            if (part["source"] is JsonObject source
                && (source["data"] is not null
                    || source["url"] is not null
                    || Str(source, "media_type").Contains("image", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (NodeHasImage(part["image_url"]) || NodeHasImage(part["url"]) || NodeHasImage(part["text"]) || NodeHasImage(part["content"]) || NodeHasImage(part["source"]))
            {
                return true;
            }
        }

        if (node is JsonArray items)
        {
            foreach (var item in items)
            {
                if (NodeHasImage(item))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string Str(JsonObject obj, string key, string fallback = "")
        => obj[key]?.ToString() ?? fallback;
}
