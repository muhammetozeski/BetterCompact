using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BetterCompactAntigravity;

/// <summary>
/// Fallback reader for Antigravity brain transcript JSONL logs
/// (brain\&lt;uuid&gt;\.system_generated\logs\transcript_full.jsonl or transcript.jsonl)
/// when the SQLite conversation database is no longer present.
/// </summary>
static class TranscriptJsonlReader
{
    static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Finds transcript_full.jsonl or transcript.jsonl for a conversation under brain/.</summary>
    public static string? FindBrainTranscriptPath(string antigravityFolder, string conversationId)
    {
        string logsDir = Path.Combine(antigravityFolder, "brain", conversationId, ".system_generated", "logs");
        string fullPath = Path.Combine(logsDir, "transcript_full.jsonl");
        if (File.Exists(fullPath)) return fullPath;
        string compactPath = Path.Combine(logsDir, "transcript.jsonl");
        return File.Exists(compactPath) ? compactPath : null;
    }

    /// <summary>Parses a brain transcript JSONL file into a normalized <see cref="CompactDocument"/>.</summary>
    public static CompactDocument Read(
        string transcriptPath,
        string conversationId,
        string titleHint,
        string workspaceHint,
        string parentIdHint,
        string parentTitleHint,
        string agentNameHint,
        CommonOptions options)
    {
        List<RawEvent> rawEvents = [];
        Dictionary<string, int> modelCounts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> toolCounts = new(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;

        int totalEntries = 0;
        int unreadable = 0;
        int reasoningCount = 0;
        int injectedCount = 0;
        int summaryCount = 0;
        int toolCallCount = 0;
        int userInputCount = 0;

        int measuredApiCalls = 0;
        long totalNewInput = 0;
        long totalOutput = 0;
        long totalCacheHit = 0;
        long lastContextTokens = 0;

        foreach (string line in File.ReadLines(transcriptPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            totalEntries++;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                int stepIndex = root.TryGetProperty("step_index", out JsonElement idxEl) && idxEl.TryGetInt32(out int si)
                    ? si
                    : totalEntries;
                string type = ReadString(root, "type");
                string source = ReadString(root, "source");
                string content = ReadString(root, "content");
                string thinking = ReadString(root, "thinking");
                string model = ReadString(root, "model");
                DateTimeOffset? ts = ParseTimestamp(ReadString(root, "created_at"));

                if (ts != null)
                {
                    if (earliest == null || ts < earliest) earliest = ts;
                    if (latest == null || ts > latest) latest = ts;
                }

                if (!string.IsNullOrWhiteSpace(model))
                {
                    string formatted = ModelNaming.FormatDisplayName(model);
                    modelCounts[formatted] = modelCounts.GetValueOrDefault(formatted) + 1;
                }

                if (type.Equals("USER_INPUT", StringComparison.OrdinalIgnoreCase))
                {
                    userInputCount++;
                    string cleanUser = ExtractUserRequest(content);
                    if (cleanUser.Length > 0)
                        rawEvents.Add(new RawEvent(stepIndex, 10, RawKind.User, ts, cleanUser, string.Empty));
                }
                else if (type.Equals("PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase))
                {
                    long inp = ReadInt64(root, "input_tokens");
                    long cache = ReadInt64(root, "cache_read_tokens");
                    long outp = ReadInt64(root, "output_tokens");
                    if (inp > 0 || cache > 0 || outp > 0)
                    {
                        measuredApiCalls++;
                        totalNewInput += inp;
                        totalCacheHit += cache;
                        totalOutput += outp;
                        lastContextTokens = inp + cache;
                    }

                    if (!string.IsNullOrWhiteSpace(thinking))
                    {
                        reasoningCount++;
                        rawEvents.Add(new RawEvent(stepIndex, 20, RawKind.Reasoning, ts, thinking.Trim(), string.Empty));
                    }

                    if (root.TryGetProperty("tool_calls", out JsonElement tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement tc in tcArr.EnumerateArray())
                        {
                            string tname = ReadString(tc, "name");
                            if (string.IsNullOrWhiteSpace(tname)) tname = "tool";
                            toolCallCount++;
                            toolCounts[tname] = toolCounts.GetValueOrDefault(tname) + 1;
                            rawEvents.Add(new RawEvent(stepIndex, 25, RawKind.Tool, ts, tname, string.Empty));

                            if (tname.Equals("send_message", StringComparison.OrdinalIgnoreCase) &&
                                tc.TryGetProperty("args", out JsonElement argsEl) &&
                                argsEl.ValueKind == JsonValueKind.Object)
                            {
                                string msg = UnquoteIfJsonString(ReadString(argsEl, "Message"));
                                if (!string.IsNullOrWhiteSpace(msg))
                                    rawEvents.Add(new RawEvent(stepIndex, 28, RawKind.SendMessage, ts, msg, "Üst Ajana Mesaj"));
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(content))
                        rawEvents.Add(new RawEvent(stepIndex, 30, RawKind.Assistant, ts, content.Trim(), string.Empty));
                }
                else if (type.Equals("SYSTEM_MESSAGE", StringComparison.OrdinalIgnoreCase))
                {
                    string cleanBody = StripSystemMessageEnvelope(content);
                    bool isAgentMsg = cleanBody.StartsWith("[Message]", StringComparison.Ordinal) &&
                                      !cleanBody.Contains("sender=system", StringComparison.OrdinalIgnoreCase) &&
                                      !cleanBody.Contains("/task-", StringComparison.OrdinalIgnoreCase);

                    if (isAgentMsg)
                    {
                        string msgBody = ProtobufReader.ExtractContentFromMessageEnvelope(cleanBody);
                        rawEvents.Add(new RawEvent(stepIndex, 12, RawKind.AgentMessage, ts, msgBody, "Üst Ajan"));
                    }
                    else if (!string.IsNullOrWhiteSpace(cleanBody))
                    {
                        injectedCount++;
                        rawEvents.Add(new RawEvent(stepIndex, 15, RawKind.Injected, ts, cleanBody, source));
                    }
                }
                else if (type.Equals("CHECKPOINT", StringComparison.OrdinalIgnoreCase))
                {
                    summaryCount++;
                    if (!string.IsNullOrWhiteSpace(content))
                        rawEvents.Add(new RawEvent(stepIndex, 18, RawKind.Summary, ts, content.Trim(), string.Empty));
                }
            }
            catch
            {
                unreadable++;
            }
        }

        bool isSubagent = userInputCount == 0 && (!string.IsNullOrWhiteSpace(parentIdHint) || !string.IsNullOrWhiteSpace(agentNameHint) || rawEvents.Any(e => e.Kind == RawKind.AgentMessage));
        int oversizedCount = 0;
        List<CompactMessage> finalMessages = ComposeEvents(rawEvents, isSubagent, options, ref oversizedCount);

        string resolvedTitle = !string.IsNullOrWhiteSpace(titleHint) && !titleHint.Equals(conversationId, StringComparison.OrdinalIgnoreCase)
            ? titleHint
            : BuildFallbackTitle(finalMessages, agentNameHint, conversationId);

        (string primaryModel, string modelFamily, IReadOnlyList<ModelUsageShare> modelShares) =
            ModelNaming.SummarizeModels(modelCounts);

        List<KeyValuePair<string, int>> topTools = toolCounts
            .OrderByDescending(p => p.Value)
            .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        TokenUsageSummary? tokenUsage = measuredApiCalls > 0
            ? new TokenUsageSummary(lastContextTokens, null, totalNewInput, totalOutput, 0, totalCacheHit, 0, measuredApiCalls)
            : null;

        long sourceSize = new FileInfo(transcriptPath).Length;

        List<KeyValuePair<string, string>> extraMeta = [];
        if (!string.IsNullOrWhiteSpace(parentTitleHint))
            extraMeta.Add(new("Üst Sohbet Başlığı", parentTitleHint));
        extraMeta.Add(new("Sohbet Türü", isSubagent ? "Alt Ajan (Yerel)" : "Yerel Sohbet"));
        extraMeta.Add(new("Konum", "Yerel"));
        extraMeta.Add(new("Veri Kaynağı", "Brain Transcript JSONL"));
        if (isSubagent && !string.IsNullOrWhiteSpace(agentNameHint))
            extraMeta.Add(new("Alt Ajan Rolü", $"`{agentNameHint}`"));

        CompactMetadata metadata = new(
            SessionId: conversationId,
            Title: resolvedTitle,
            HarnessDisplayName: "Antigravity",
            HarnessFileToken: "Antigravity",
            AssistantDisplayName: "Antigravity",
            PrimaryModelDisplay: primaryModel,
            ModelFamily: modelFamily,
            ModelShares: modelShares,
            SourcePaths: [transcriptPath],
            WorkingDirectory: workspaceHint,
            ParentSessionId: parentIdHint,
            StartedAt: earliest,
            EndedAt: latest,
            ExportedAt: DateTimeOffset.Now,
            TokenUsage: tokenUsage,
            SourceSizeBytes: sourceSize,
            ExtraMetadata: extraMeta);

        CompactStatistics statistics = new(
            TotalEntries: totalEntries,
            UnreadableEntries: unreadable,
            DuplicateEntries: 0,
            UserMessages: finalMessages.Count(m => m.Kind == CompactMessageKind.User),
            SlashCommands: 0,
            AssistantMessages: finalMessages.Count(m => m.Kind == CompactMessageKind.Assistant),
            ReasoningBlocks: reasoningCount,
            InjectedBlocks: injectedCount,
            CompactSummaries: summaryCount,
            ToolCalls: toolCallCount,
            ToolResults: 0,
            Attachments: 0,
            OversizedMessages: oversizedCount,
            TopTools: topTools,
            EntryUnitName: "adım");

        return new CompactDocument(metadata, finalMessages, statistics);
    }

    static List<CompactMessage> ComposeEvents(List<RawEvent> rawEvents, bool isSubagent, CommonOptions options, ref int oversizedCount)
    {
        rawEvents.Sort((a, b) =>
        {
            int cmp = a.StepIndex.CompareTo(b.StepIndex);
            return cmp != 0 ? cmp : a.Priority.CompareTo(b.Priority);
        });

        // Deduplicate send_message followed by identical assistant text.
        HashSet<int> skippedIndices = [];
        for (int i = 0; i < rawEvents.Count; i++)
        {
            if (rawEvents[i].Kind != RawKind.SendMessage) continue;
            for (int j = i + 1; j < rawEvents.Count && j <= i + 4; j++)
            {
                if (rawEvents[j].Kind == RawKind.Assistant &&
                    string.Equals(rawEvents[j].Text.Trim(), rawEvents[i].Text.Trim(), StringComparison.Ordinal))
                {
                    skippedIndices.Add(i);
                    break;
                }
            }
        }

        List<CompactMessage> result = [];
        Dictionary<string, int> pendingTools = [];

        void FlushTools()
        {
            if (pendingTools.Count == 0) return;
            if (options.KeepToolActivity)
            {
                int total = pendingTools.Values.Sum();
                string breakdown = string.Join(", ", pendingTools
                    .OrderByDescending(p => p.Value)
                    .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(p => $"{p.Key} x{p.Value}"));
                result.Add(new CompactMessage(CompactMessageKind.ToolActivity, null, $"{total} araç çağrısı — {breakdown}"));
            }
            pendingTools.Clear();
        }

        for (int i = 0; i < rawEvents.Count; i++)
        {
            if (skippedIndices.Contains(i)) continue;
            RawEvent ev = rawEvents[i];

            if (ev.Kind == RawKind.Tool)
            {
                pendingTools[ev.Text] = pendingTools.GetValueOrDefault(ev.Text) + 1;
                continue;
            }

            if (ev.Kind == RawKind.Reasoning && !options.KeepReasoning) continue;
            if (ev.Kind == RawKind.Injected && !options.KeepInjected) continue;
            if (ev.Kind == RawKind.Summary && !options.KeepCompactSummaries) continue;
            if (ev.Kind == RawKind.SendMessage && !isSubagent) continue;
            if (ev.Kind == RawKind.AgentMessage && !isSubagent && !options.KeepInjected) continue;

            FlushTools();

            (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(ev.Text.Trim(), options);
            if (wasTruncated) oversizedCount++;
            if (trimmed.Length == 0) continue;

            CompactMessageKind kind = ev.Kind switch
            {
                RawKind.User => CompactMessageKind.User,
                RawKind.AgentMessage => isSubagent ? CompactMessageKind.User : CompactMessageKind.Injected,
                RawKind.Assistant => CompactMessageKind.Assistant,
                RawKind.SendMessage => CompactMessageKind.Assistant,
                RawKind.Reasoning => CompactMessageKind.Reasoning,
                RawKind.Summary => CompactMessageKind.CompactSummary,
                _ => CompactMessageKind.Injected
            };

            if (kind == CompactMessageKind.Assistant &&
                ev.Subtitle.Length == 0 &&
                result.Count > 0 &&
                result[^1].Kind == CompactMessageKind.Assistant &&
                result[^1].Subtitle.Length == 0)
            {
                CompactMessage prev = result[^1];
                result[^1] = prev with { Text = $"{prev.Text}\n\n{trimmed}" };
            }
            else
            {
                result.Add(new CompactMessage(kind, ev.Timestamp, trimmed, ev.Subtitle));
            }
        }

        FlushTools();
        return result;
    }

    static string ExtractUserRequest(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;
        const string startTag = "<USER_REQUEST>";
        const string endTag = "</USER_REQUEST>";
        int start = content.IndexOf(startTag, StringComparison.Ordinal);
        int end = content.IndexOf(endTag, StringComparison.Ordinal);
        if (start >= 0 && end > start)
            return content[(start + startTag.Length)..end].Trim();
        return content.Trim();
    }

    static string StripSystemMessageEnvelope(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;
        const string startTag = "<SYSTEM_MESSAGE>";
        const string endTag = "</SYSTEM_MESSAGE>";
        int start = content.IndexOf(startTag, StringComparison.Ordinal);
        int end = content.IndexOf(endTag, StringComparison.Ordinal);
        if (start >= 0 && end > start)
            return content[(start + startTag.Length)..end].Trim();
        return content.Trim();
    }

    static string UnquoteIfJsonString(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(value) ?? value;
            }
            catch { }
        }
        return value;
    }

    static string BuildFallbackTitle(List<CompactMessage> messages, string agentName, string fallbackId)
    {
        if (!string.IsNullOrWhiteSpace(agentName))
            return $"Alt Ajan ({agentName})";

        CompactMessage? first = messages.FirstOrDefault(m => m.Kind is CompactMessageKind.User or CompactMessageKind.Assistant && m.Text.Length > 0);
        if (first != null)
        {
            string line = first.Text.ReplaceLineEndings(" ").Trim();
            if (line.Length > 64) line = line[..64].Trim();
            if (line.Length > 0) return line;
        }
        return fallbackId;
    }

    static string ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? string.Empty)
            : string.Empty;

    static long ReadInt64(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)
            ? v
            : 0;

    static DateTimeOffset? ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
            ? parsed.ToLocalTime()
            : null;

    enum RawKind { User, AgentMessage, Injected, Summary, Reasoning, Tool, SendMessage, Assistant }

    readonly record struct RawEvent(int StepIndex, int Priority, RawKind Kind, DateTimeOffset? Timestamp, string Text, string Subtitle);
}
