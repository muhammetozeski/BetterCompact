using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BetterCompactAntigravity;

/// <summary>
/// Reads Antigravity conversations from local SQLite databases (steps + optional summaries/FTS),
/// live Language Server RPC (for remote/cloudproxy or in-memory sessions), and brain transcript JSONL logs.
/// Supports normal chats, subagents, /btw side chats, image-only turns, and remote sessions.
/// </summary>
sealed class ConversationReader
{
    const bool IsLogEnabled = true;
    const int UserStepType = 14;
    const int GenerationStepType = 15;
    const int ErrorStepType = 17;
    const int SummaryStepType = 23;
    const int SystemMessageStepType = 101;
    const int ToolCallStepType = 132;

    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    readonly CommonOptions options;

    public ConversationReader(CommonOptions options) => this.options = options;

    /// <summary>Returns the default Antigravity data folder (%USERPROFILE%\.gemini\antigravity).</summary>
    public static string DefaultAntigravityFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity");

    /// <summary>Lists recent or title-matching Antigravity conversations from conversation_summaries.db.</summary>
    public static List<SessionSummaryItem> ListSessions(int limit, string? query = null)
    {
        string antigravityFolder = DefaultAntigravityFolder();
        string summariesPath = Path.Combine(antigravityFolder, "conversation_summaries.db");
        if (!File.Exists(summariesPath))
            throw new FileNotFoundException($"Antigravity özet veritabanı bulunamadı: {summariesPath}");

        using NativeSqlite db = NativeSqlite.OpenReadOnly(summariesPath);
        string sql = string.IsNullOrWhiteSpace(query)
            ? $"SELECT conversation_id, title, last_modified_time, workspace_uris, agent_name FROM conversation_summaries ORDER BY last_modified_time DESC LIMIT {Math.Max(1, limit)};"
            : $"SELECT conversation_id, title, last_modified_time, workspace_uris, agent_name FROM conversation_summaries WHERE title LIKE ? OR workspace_uris LIKE ? OR agent_name LIKE ? ORDER BY last_modified_time DESC LIMIT {Math.Max(1, limit)};";

        using NativeSqlite.SqliteStatement stmt = string.IsNullOrWhiteSpace(query)
            ? db.Prepare(sql)
            : db.Prepare(sql, $"%{query}%", $"%{query}%", $"%{query}%");

        List<SessionSummaryItem> items = [];
        while (stmt.Read())
        {
            string id = stmt.GetText(0);
            string title = stmt.GetText(1);
            DateTimeOffset? lastMod = ParseIsoTimestamp(stmt.GetText(2));
            string workspace = ParseFirstWorkspacePath(stmt.GetText(3));
            string agentName = stmt.GetText(4).Trim();
            if (string.IsNullOrWhiteSpace(title) && agentName.Length > 0)
                title = $"[Alt Ajan: {agentName}]";
            string dbPath = Path.Combine(antigravityFolder, "conversations", id + ".db");
            items.Add(new SessionSummaryItem(id, title, lastMod, workspace, dbPath));
        }

        return items;
    }

    /// <summary>
    /// Reads one Antigravity conversation from the best available source:
    /// explicit file (.db/.jsonl), local SQLite .db, live Language Server RPC (remote/cloudproxy),
    /// brain transcript JSONL, or FTS index fallback.
    /// </summary>
    public CompactDocument Read(string conversationId, string? explicitPath = null, string? explicitCascadeId = null)
    {
        string antigravityFolder = DefaultAntigravityFolder();
        string defaultSummariesPath = Path.Combine(antigravityFolder, "conversation_summaries.db");

        // Direct .jsonl path supplied by caller.
        if (!string.IsNullOrWhiteSpace(explicitPath) &&
            explicitPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(explicitPath))
                throw new FileNotFoundException($"Antigravity transcript dosyası bulunamadı: {explicitPath}");

            SummaryRow? jsonlSummary = TryReadSummary(defaultSummariesPath, conversationId);
            string? parentTitle = TryReadTitle(defaultSummariesPath, jsonlSummary?.ParentConversationId);
            return TranscriptJsonlReader.Read(
                explicitPath,
                conversationId,
                jsonlSummary?.Title ?? string.Empty,
                jsonlSummary?.WorkspacePath ?? string.Empty,
                jsonlSummary?.ParentConversationId ?? string.Empty,
                parentTitle ?? string.Empty,
                jsonlSummary?.AgentName ?? string.Empty,
                options);
        }

        string conversationPath = !string.IsNullOrWhiteSpace(explicitPath)
            ? explicitPath
            : Path.Combine(antigravityFolder, "conversations", conversationId + ".db");

        string summariesPath = ResolveSummariesPath(conversationPath, defaultSummariesPath);
        SummaryRow? summary = TryReadSummary(summariesPath, conversationId);

        // Source 1: Local SQLite database (normal chats, subagents, /btw side chats).
        if (File.Exists(conversationPath))
        {
            Log($"Reading local Antigravity DB conversation={conversationId}; db={conversationPath}", isRun: IsLogEnabled);
            StepScanResult scan = ScanConversationDatabase(conversationPath);

            // If local DB has 0 steps, check live RPC in case the active session hasn't flushed to SQLite yet.
            if (scan.TotalSteps == 0 && string.IsNullOrWhiteSpace(explicitPath))
            {
                LanguageServerClient.RpcConversationPayload? liveRpc =
                    LanguageServerClient.TryFetchConversation(antigravityFolder, conversationId, explicitCascadeId);
                if (liveRpc != null)
                {
                    StepScanResult rpcScan = ScanRpcPayload(liveRpc, out string rpcTitle, out string rpcParentId);
                    if (rpcScan.TotalSteps > 0)
                    {
                        return BuildDocument(
                            conversationId,
                            rpcScan,
                            summary,
                            summariesPath,
                            rpcTitle,
                            rpcParentId,
                            dataSourceLabel: "Language Server RPC",
                            isRemote: IsRemoteCascade(rpcScan.RemoteCascadePath, liveRpc.EffectiveCascadeId, hasLocalDb: true),
                            sourcePaths: BuildRpcSourcePaths(liveRpc),
                            sourceSizeBytes: Encoding.UTF8.GetByteCount(liveRpc.StepsRawJson));
                    }
                }
            }

            // Supplement missing text (if any legacy DB step lacked inline text) from FTS when available.
            if (File.Exists(summariesPath))
                SupplementMissingTextFromFts(summariesPath, conversationId, scan);

            List<string> sourcePaths = File.Exists(summariesPath) && summary != null
                ? [summariesPath, conversationPath]
                : [conversationPath];

            long sourceSize = new FileInfo(conversationPath).Length;
            return BuildDocument(
                conversationId,
                scan,
                summary,
                summariesPath,
                rpcTitle: string.Empty,
                rpcParentId: string.Empty,
                dataSourceLabel: "Yerel SQLite",
                isRemote: false,
                sourcePaths,
                sourceSize);
        }

        // If caller explicitly passed a non-existent .db file path, report that directly.
        if (!string.IsNullOrWhiteSpace(explicitPath))
            throw new FileNotFoundException($"Antigravity sohbet veritabanı bulunamadı: {explicitPath}");

        // Source 2: Live Language Server RPC (remote/cloudproxy chats like ACE devbox or in-memory chats).
        Log($"Local DB missing for {conversationId}; trying Antigravity Language Server RPC.", isRun: IsLogEnabled);
        LanguageServerClient.RpcConversationPayload? rpcPayload =
            LanguageServerClient.TryFetchConversation(antigravityFolder, conversationId, explicitCascadeId);
        if (rpcPayload != null)
        {
            StepScanResult rpcScan = ScanRpcPayload(rpcPayload, out string rpcTitle, out string rpcParentId);
            return BuildDocument(
                conversationId,
                rpcScan,
                summary,
                summariesPath,
                rpcTitle,
                rpcParentId,
                dataSourceLabel: "Language Server RPC",
                isRemote: IsRemoteCascade(rpcScan.RemoteCascadePath, rpcPayload.EffectiveCascadeId, hasLocalDb: false),
                sourcePaths: BuildRpcSourcePaths(rpcPayload),
                sourceSizeBytes: Encoding.UTF8.GetByteCount(rpcPayload.StepsRawJson));
        }

        // Source 3: Brain transcript JSONL fallback (when .db was deleted but brain logs remain).
        string? brainTranscript = TranscriptJsonlReader.FindBrainTranscriptPath(antigravityFolder, conversationId);
        if (brainTranscript != null)
        {
            Log($"Using brain transcript JSONL fallback for {conversationId}: {brainTranscript}", isRun: IsLogEnabled);
            string? parentTitle = TryReadTitle(summariesPath, summary?.ParentConversationId);
            return TranscriptJsonlReader.Read(
                brainTranscript,
                conversationId,
                summary?.Title ?? string.Empty,
                summary?.WorkspacePath ?? string.Empty,
                summary?.ParentConversationId ?? string.Empty,
                parentTitle ?? string.Empty,
                summary?.AgentName ?? string.Empty,
                options);
        }

        // Source 4: FTS-only fallback if conversation_summaries.db still holds indexed message text.
        if (File.Exists(summariesPath))
        {
            List<IndexedMessage> ftsOnly = ReadFtsMessages(summariesPath, conversationId);
            if (ftsOnly.Count > 0)
            {
                Log($"Using FTS-only fallback for {conversationId}; messages={ftsOnly.Count}", isRun: IsLogEnabled);
                StepScanResult ftsScan = new() { TotalSteps = ftsOnly.Count };
                foreach (IndexedMessage m in ftsOnly)
                {
                    if (m.Kind == CompactMessageKind.User)
                        ftsScan.UserMessages.Add(new StepTextEntry(m.StepIndex, null, m.Text, string.Empty));
                    else
                        ftsScan.AssistantMessages.Add(new StepTextEntry(m.StepIndex, null, m.Text, string.Empty));
                }

                return BuildDocument(
                    conversationId,
                    ftsScan,
                    summary,
                    summariesPath,
                    rpcTitle: string.Empty,
                    rpcParentId: string.Empty,
                    dataSourceLabel: "FTS Önbelleği",
                    isRemote: false,
                    sourcePaths: [summariesPath],
                    sourceSizeBytes: ftsOnly.Sum(m => (long)StrictUtf8.GetByteCount(m.Text)));
            }
        }

        throw new FileNotFoundException(
            $"Antigravity sohbeti yerel veritabanında, çalışan Language Server'da (uzak sohbetler için Antigravity açık olmalı) veya brain kayıtlarında bulunamadı: {conversationId}");
    }

    CompactDocument BuildDocument(
        string conversationId,
        StepScanResult scan,
        SummaryRow? summary,
        string summariesPath,
        string rpcTitle,
        string rpcParentId,
        string dataSourceLabel,
        bool isRemote,
        IReadOnlyList<string> sourcePaths,
        long sourceSizeBytes)
    {
        string parentId = FirstNonEmpty(summary?.ParentConversationId, scan.ParentConversationId, scan.ForkParentConversationId, rpcParentId);
        string rootId = scan.RootConversationId;
        string workspace = FirstNonEmpty(summary?.WorkspacePath, scan.WorkspacePath);
        string agentName = FirstNonEmpty(summary?.AgentName, scan.SubagentType);
        string subagentRole = scan.SubagentRole;

        bool isBtwSideChat = scan.TrajectoryType == 22;
        bool isForked = !string.IsNullOrWhiteSpace(scan.ForkParentConversationId);
        bool isSubagent = !isBtwSideChat &&
                          scan.UserMessages.Count == 0 &&
                          (scan.AgentMessages.Count > 0 ||
                           !string.IsNullOrWhiteSpace(parentId) ||
                           !string.IsNullOrWhiteSpace(agentName) ||
                           !string.IsNullOrWhiteSpace(subagentRole));

        int oversizedCount = 0;
        List<CompactMessage> finalMessages = MergeTimeline(scan, isSubagent, ref oversizedCount);

        if (finalMessages.Count == 0)
        {
            finalMessages.Add(new CompactMessage(
                CompactMessageKind.ToolActivity,
                null,
                "Bu sohbette dışa aktarılacak metin mesajı bulunmuyor."));
        }

        string title = ResolveTitle(
            conversationId,
            summary?.Title,
            rpcTitle,
            isSubagent,
            agentName,
            subagentRole,
            finalMessages);

        (string primaryModel, string modelFamily, IReadOnlyList<ModelUsageShare> modelShares) =
            ModelNaming.SummarizeModels(scan.ModelCounts);

        List<KeyValuePair<string, int>> topTools = scan.ToolNameCounts
            .OrderByDescending(p => p.Value)
            .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        TokenUsageSummary? tokenUsage = scan.MeasuredApiCalls > 0
            ? new TokenUsageSummary(
                scan.LastContextTokens,
                scan.ContextWindowLimit,
                scan.TotalNewInput,
                scan.TotalOutput,
                scan.TotalReasoningOutput,
                scan.TotalCacheHit,
                CacheWriteTokens: 0,
                scan.MeasuredApiCalls)
            : null;

        DateTimeOffset? endedAt = scan.LatestTimestamp ?? summary?.LastModified ?? summary?.LastUserInput;

        int injectedStat = scan.InjectedEntries.Count + (isSubagent ? 0 : scan.AgentMessages.Count);
        string? parentTitle = TryReadTitle(summariesPath, parentId);
        List<KeyValuePair<string, string>> extraMeta = BuildExtraMetadata(
            conversationId,
            scan,
            summary,
            parentId,
            parentTitle,
            rootId,
            agentName,
            subagentRole,
            isRemote,
            isSubagent,
            isBtwSideChat,
            isForked,
            dataSourceLabel);

        CompactMetadata metadata = new(
            SessionId: conversationId,
            Title: title,
            HarnessDisplayName: "Antigravity",
            HarnessFileToken: "Antigravity",
            AssistantDisplayName: "Antigravity",
            PrimaryModelDisplay: primaryModel,
            ModelFamily: modelFamily,
            ModelShares: modelShares,
            SourcePaths: sourcePaths,
            WorkingDirectory: workspace,
            ParentSessionId: parentId,
            StartedAt: scan.EarliestTimestamp,
            EndedAt: endedAt,
            ExportedAt: DateTimeOffset.Now,
            TokenUsage: tokenUsage,
            SourceSizeBytes: sourceSizeBytes,
            ExtraMetadata: extraMeta);

        CompactStatistics statistics = new(
            TotalEntries: Math.Max(summary?.StepCount ?? 0, scan.TotalSteps),
            UnreadableEntries: 0,
            DuplicateEntries: 0,
            UserMessages: finalMessages.Count(m => m.Kind == CompactMessageKind.User),
            SlashCommands: 0,
            AssistantMessages: finalMessages.Count(m => m.Kind == CompactMessageKind.Assistant),
            ReasoningBlocks: scan.ReasoningEntries.Count,
            InjectedBlocks: injectedStat,
            CompactSummaries: scan.SummarySteps,
            ToolCalls: scan.ToolCallSteps,
            ToolResults: 0,
            Attachments: 0,
            OversizedMessages: oversizedCount,
            TopTools: topTools,
            EntryUnitName: "adım");

        return new CompactDocument(metadata, finalMessages, statistics);
    }

    List<CompactMessage> MergeTimeline(StepScanResult scan, bool isSubagent, ref int oversizedCount)
    {
        List<(int StepIndex, int OrderPriority, CompactMessage Message)> timeline = [];
        HashSet<int> handledUserImageSteps = [];

        // 1. User messages
        foreach (StepTextEntry msg in scan.UserMessages)
        {
            (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(msg.Text.Trim(), options);
            if (wasTruncated) oversizedCount++;

            UserImageInfo? images = null;
            if (scan.UserImagesByIdx.TryGetValue(msg.StepIndex, out UserImageInfo foundImages))
            {
                images = foundImages;
                handledUserImageSteps.Add(msg.StepIndex);
            }

            if (trimmed.Length == 0 && images == null) continue;

            timeline.Add((
                msg.StepIndex,
                10,
                new CompactMessage(
                    CompactMessageKind.User,
                    msg.Timestamp,
                    trimmed,
                    msg.Subtitle,
                    ImageCount: images?.Count ?? 0,
                    ImagePaths: images?.ExistingPaths)));
        }

        // Preserve image-only user turns.
        foreach ((int stepIdx, UserImageInfo images) in scan.UserImagesByIdx)
        {
            if (handledUserImageSteps.Contains(stepIdx)) continue;
            scan.StepTimestampsByIdx.TryGetValue(stepIdx, out DateTimeOffset? ts);
            timeline.Add((
                stepIdx,
                10,
                new CompactMessage(
                    CompactMessageKind.User,
                    ts,
                    string.Empty,
                    ImageCount: images.Count,
                    ImagePaths: images.ExistingPaths)));
        }

        // 2. Agent messages (primary input stream for subagents; optional injected block in normal chats).
        foreach (StepTextEntry am in scan.AgentMessages)
        {
            if (!isSubagent && !options.KeepInjected) continue;
            (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(am.Text.Trim(), options);
            if (wasTruncated) oversizedCount++;
            if (trimmed.Length == 0) continue;

            if (isSubagent)
            {
                string label = string.IsNullOrWhiteSpace(am.Subtitle) ? "Üst Ajan" : am.Subtitle;
                timeline.Add((am.StepIndex, 12, new CompactMessage(CompactMessageKind.User, am.Timestamp, trimmed, label)));
            }
            else
            {
                string label = string.IsNullOrWhiteSpace(am.Subtitle) ? "Ajan Mesajı" : am.Subtitle;
                timeline.Add((am.StepIndex, 14, new CompactMessage(CompactMessageKind.Injected, am.Timestamp, trimmed, label)));
            }
        }

        // 3. Optional injected system messages (--injected)
        if (options.KeepInjected)
        {
            foreach (StepTextEntry inj in scan.InjectedEntries)
            {
                (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(inj.Text.Trim(), options);
                if (wasTruncated) oversizedCount++;
                if (trimmed.Length == 0) continue;
                timeline.Add((inj.StepIndex, 15, new CompactMessage(CompactMessageKind.Injected, inj.Timestamp, trimmed, inj.Subtitle)));
            }
        }

        // 4. Optional checkpoint summaries (--summaries)
        if (options.KeepCompactSummaries)
        {
            foreach (StepTextEntry sum in scan.SummaryEntries)
            {
                (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(sum.Text.Trim(), options);
                if (wasTruncated) oversizedCount++;
                if (trimmed.Length == 0) continue;
                timeline.Add((sum.StepIndex, 18, new CompactMessage(CompactMessageKind.CompactSummary, sum.Timestamp, trimmed)));
            }
        }

        // 5. Optional reasoning blocks (--reasoning)
        if (options.KeepReasoning)
        {
            foreach (ReasoningEntry r in scan.ReasoningEntries)
            {
                (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(r.Text, options);
                if (wasTruncated) oversizedCount++;
                if (trimmed.Length == 0) continue;
                timeline.Add((r.StepIndex, 20, new CompactMessage(CompactMessageKind.Reasoning, r.Timestamp, trimmed)));
            }
        }

        // 6. Subagent outgoing send_message reports (deduplicated against identical nearby assistant text).
        if (isSubagent && scan.SubagentSendMessages.Count > 0)
        {
            foreach (StepTextEntry sm in scan.SubagentSendMessages)
            {
                string rawClean = sm.Text.Trim();
                if (rawClean.Length == 0) continue;

                bool duplicatedByAssistant = scan.AssistantMessages.Any(a =>
                    a.StepIndex >= sm.StepIndex &&
                    a.StepIndex <= sm.StepIndex + 6 &&
                    string.Equals(a.Text.Trim(), rawClean, StringComparison.Ordinal));
                if (duplicatedByAssistant) continue;

                (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(rawClean, options);
                if (wasTruncated) oversizedCount++;
                timeline.Add((sm.StepIndex, 28, new CompactMessage(CompactMessageKind.Assistant, sm.Timestamp, trimmed, "Üst Ajana Mesaj")));
            }
        }

        // 7. Assistant messages
        foreach (StepTextEntry msg in scan.AssistantMessages)
        {
            (string trimmed, bool wasTruncated) = ExportPipeline.ApplySizeLimit(msg.Text.Trim(), options);
            if (wasTruncated) oversizedCount++;
            if (trimmed.Length == 0) continue;
            timeline.Add((msg.StepIndex, 30, new CompactMessage(CompactMessageKind.Assistant, msg.Timestamp, trimmed, msg.Subtitle)));
        }

        timeline.Sort((a, b) =>
        {
            int cmp = a.StepIndex.CompareTo(b.StepIndex);
            return cmp != 0 ? cmp : a.OrderPriority.CompareTo(b.OrderPriority);
        });

        // Interleave grouped tool activity summaries between messages while merging consecutive assistant chunks.
        List<CompactMessage> result = [];
        int toolCursor = 0;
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

        foreach (var entry in timeline)
        {
            while (toolCursor < scan.ToolEvents.Count && scan.ToolEvents[toolCursor].StepIndex < entry.StepIndex)
            {
                string toolName = scan.ToolEvents[toolCursor].ToolName;
                pendingTools[toolName] = pendingTools.GetValueOrDefault(toolName) + 1;
                toolCursor++;
            }

            FlushTools();

            if (entry.Message.Kind == CompactMessageKind.Assistant &&
                entry.Message.Subtitle.Length == 0 &&
                result.Count > 0 &&
                result[^1].Kind == CompactMessageKind.Assistant &&
                result[^1].Subtitle.Length == 0)
            {
                CompactMessage prev = result[^1];
                result[^1] = prev with { Text = $"{prev.Text}\n\n{entry.Message.Text}" };
            }
            else
            {
                result.Add(entry.Message);
            }
        }

        while (toolCursor < scan.ToolEvents.Count)
        {
            string toolName = scan.ToolEvents[toolCursor].ToolName;
            pendingTools[toolName] = pendingTools.GetValueOrDefault(toolName) + 1;
            toolCursor++;
        }
        FlushTools();

        return result;
    }

    StepScanResult ScanConversationDatabase(string path)
    {
        StepScanResult scan = new();
        using NativeSqlite db = NativeSqlite.OpenReadOnly(path);

        using (NativeSqlite.SqliteStatement stmt = db.Prepare(
            "SELECT idx, step_type, metadata, CASE WHEN step_type IN (14, 15, 23, 101) THEN step_payload ELSE NULL END FROM steps ORDER BY idx ASC;"))
        {
            while (stmt.Read())
            {
                scan.TotalSteps++;
                int idx = checked((int)stmt.GetInt64(0));
                int stepType = checked((int)stmt.GetInt64(1));
                byte[] metadata = stmt.GetBlob(2);

                ProtobufReader.StepTimestamps ts = metadata.Length > 0
                    ? ProtobufReader.ExtractTimestamps(metadata)
                    : default;

                if (ts.CreatedAt != null)
                {
                    scan.StepTimestampsByIdx[idx] = ts.CreatedAt;
                    if (scan.EarliestTimestamp == null || ts.CreatedAt < scan.EarliestTimestamp)
                        scan.EarliestTimestamp = ts.CreatedAt;
                }
                if (ts.CompletedAt != null)
                {
                    if (scan.LatestTimestamp == null || ts.CompletedAt > scan.LatestTimestamp)
                        scan.LatestTimestamp = ts.CompletedAt;
                }

                switch (stepType)
                {
                    case UserStepType:
                        byte[] userPayload = stmt.GetBlob(3);
                        if (userPayload.Length > 0)
                        {
                            ProtobufReader.UserStepData userData = ProtobufReader.ExtractUserStep(userPayload);
                            if (userData.Text.Length > 0)
                                scan.UserMessages.Add(new StepTextEntry(idx, ts.CreatedAt, userData.Text, string.Empty));

                            if (userData.ImagePaths.Count > 0)
                            {
                                List<string> existingPaths = [];
                                foreach (string rawPath in userData.ImagePaths)
                                {
                                    string? normalized = NormalizeLocalFilePath(rawPath);
                                    if (!string.IsNullOrWhiteSpace(normalized) && File.Exists(normalized))
                                        existingPaths.Add(normalized);
                                }
                                scan.UserImagesByIdx[idx] = new UserImageInfo(userData.ImagePaths.Count, existingPaths);
                            }
                        }
                        break;

                    case GenerationStepType:
                        scan.GenerationSteps++;
                        if (metadata.Length > 0)
                        {
                            ProtobufReader.StepUsage usage = ProtobufReader.ExtractStepUsage(metadata);
                            if (usage.HasUsage)
                            {
                                scan.MeasuredApiCalls++;
                                scan.TotalNewInput += usage.NewInput;
                                scan.TotalOutput += usage.OutputTotal;
                                scan.TotalCacheHit += usage.CacheHit;
                                scan.TotalReasoningOutput += usage.OutputThinking;
                                scan.LastContextTokens = usage.NewInput + usage.CacheHit;
                            }
                        }

                        byte[] plannerPayload = stmt.GetBlob(3);
                        if (plannerPayload.Length > 0)
                        {
                            ProtobufReader.PlannerStepData planner = ProtobufReader.ExtractPlannerStep(plannerPayload);
                            if (planner.ResponseText.Length > 0)
                                scan.AssistantMessages.Add(new StepTextEntry(idx, ts.CreatedAt, planner.ResponseText, string.Empty));
                            if (!string.IsNullOrWhiteSpace(planner.ReasoningText))
                                scan.ReasoningEntries.Add(new ReasoningEntry(idx, ts.CreatedAt, planner.ReasoningText));
                            foreach (ProtobufReader.SendMessageCall sendCall in planner.SendMessages)
                                scan.SubagentSendMessages.Add(new StepTextEntry(idx, ts.CreatedAt, sendCall.Message, sendCall.Recipient));
                        }
                        break;

                    case SystemMessageStepType:
                        byte[] sysPayload = stmt.GetBlob(3);
                        if (sysPayload.Length > 0)
                        {
                            ProtobufReader.SystemMessageData sys = ProtobufReader.ExtractSystemMessage(sysPayload);
                            if (sys.EventType.Equals("agent_message", StringComparison.OrdinalIgnoreCase))
                            {
                                string body = !string.IsNullOrWhiteSpace(sys.CleanAgentMessage)
                                    ? sys.CleanAgentMessage
                                    : sys.RawMessage;
                                if (body.Length > 0)
                                    scan.AgentMessages.Add(new StepTextEntry(idx, ts.CreatedAt, body, FormatAgentSenderLabel(sys.Title)));
                            }
                            else if (sys.RawMessage.Length > 0)
                            {
                                if (sys.EventType.Equals("fork_notice", StringComparison.OrdinalIgnoreCase) &&
                                    string.IsNullOrWhiteSpace(scan.ForkParentConversationId))
                                {
                                    scan.ForkParentConversationId = ExtractForkParentId(sys.RawMessage);
                                }
                                string subtitle = string.IsNullOrWhiteSpace(sys.EventType) ? "Sistem" : sys.EventType;
                                scan.InjectedEntries.Add(new StepTextEntry(idx, ts.CreatedAt, sys.RawMessage, subtitle));
                            }
                        }
                        break;

                    case SummaryStepType:
                        scan.SummarySteps++;
                        byte[] sumPayload = stmt.GetBlob(3);
                        if (sumPayload.Length > 0)
                        {
                            string? sumText = ProtobufReader.ExtractCheckpointSummary(sumPayload);
                            if (!string.IsNullOrWhiteSpace(sumText))
                                scan.SummaryEntries.Add(new StepTextEntry(idx, ts.CreatedAt, sumText, string.Empty));
                        }
                        break;

                    case ToolCallStepType:
                        RecordToolEvent(scan, idx, metadata.Length > 0 ? (ProtobufReader.ExtractToolName(metadata) ?? "tool") : "tool");
                        break;

                    case ErrorStepType:
                        scan.ErrorSteps++;
                        break;

                    default:
                        // Legacy Antigravity versions stored tools under separate step_type numbers with metadata.f4.f2 tool name.
                        if (metadata.Length > 0)
                        {
                            string? legacyToolName = ProtobufReader.ExtractToolName(metadata);
                            if (!string.IsNullOrWhiteSpace(legacyToolName))
                                RecordToolEvent(scan, idx, legacyToolName);
                        }
                        break;
                }
            }
        }

        // Read trajectory_meta for trajectory_type (e.g. 22 = /btw side chat).
        try
        {
            using NativeSqlite.SqliteStatement tmStmt = db.Prepare("SELECT trajectory_type FROM trajectory_meta LIMIT 1;");
            if (tmStmt.Read())
                scan.TrajectoryType = checked((int)tmStmt.GetInt64(0));
        }
        catch { }

        // Read parent_references for /btw branch step index and parent conversation ID.
        try
        {
            using NativeSqlite.SqliteStatement prStmt = db.Prepare("SELECT data FROM parent_references ORDER BY idx DESC LIMIT 1;");
            if (prStmt.Read())
            {
                byte[] prBlob = prStmt.GetBlob(0);
                if (prBlob.Length > 0)
                {
                    ProtobufReader.ParentReferenceInfo pr = ProtobufReader.ExtractParentReference(prBlob);
                    if (pr.BranchStepIndex > 0) scan.BranchStepIndex = pr.BranchStepIndex;
                    if (string.IsNullOrWhiteSpace(scan.ParentConversationId) && !string.IsNullOrWhiteSpace(pr.ParentConversationId))
                        scan.ParentConversationId = pr.ParentConversationId;
                }
            }
        }
        catch { }

        // Read trajectory_metadata_blob for parent conversation ID, root ID, workspace URI, and subagent role/type.
        try
        {
            using NativeSqlite.SqliteStatement metaStmt = db.Prepare("SELECT data FROM trajectory_metadata_blob LIMIT 1;");
            if (metaStmt.Read())
            {
                byte[] blob = metaStmt.GetBlob(0);
                if (blob.Length > 0)
                {
                    ProtobufReader.TrajectoryMetadataInfo tm = ProtobufReader.ExtractTrajectoryMetadata(blob);
                    if (string.IsNullOrWhiteSpace(scan.ParentConversationId))
                        scan.ParentConversationId = tm.ParentConversationId;
                    scan.RootConversationId = tm.RootConversationId;
                    scan.WorkspacePath = NormalizeLocalFilePath(tm.WorkspaceUri) ?? string.Empty;
                    scan.SubagentType = tm.SubagentType;
                    scan.SubagentRole = tm.SubagentRole;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"Optional trajectory_metadata_blob read failed: {ex.Message}", isRun: IsLogEnabled);
        }

        // Extract model names and context window limit from gen_metadata.
        try
        {
            using NativeSqlite.SqliteStatement genStmt = db.Prepare("SELECT data FROM gen_metadata ORDER BY idx ASC;");
            while (genStmt.Read())
            {
                byte[] blob = genStmt.GetBlob(0);
                if (blob.Length == 0) continue;

                ProtobufReader.GenMetadataInfo info = ProtobufReader.ExtractGenMetadata(blob);
                if (info.ContextLimit is > 0)
                    scan.ContextWindowLimit = info.ContextLimit;

                string? rawModel = !string.IsNullOrWhiteSpace(info.ModelDisplay) ? info.ModelDisplay : info.ModelSlug;
                if (!string.IsNullOrWhiteSpace(rawModel))
                {
                    string formatted = ModelNaming.FormatDisplayName(rawModel);
                    scan.ModelCounts[formatted] = scan.ModelCounts.GetValueOrDefault(formatted) + 1;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"Optional gen_metadata read failed: {ex.Message}", isRun: IsLogEnabled);
        }

        return scan;
    }

    StepScanResult ScanRpcPayload(
        LanguageServerClient.RpcConversationPayload payload,
        out string rpcTitle,
        out string rpcParentId)
    {
        StepScanResult scan = new();
        rpcTitle = string.Empty;
        rpcParentId = string.Empty;

        // Parse optional ConversationService/GetConversation response for title & parentId.
        if (!string.IsNullOrWhiteSpace(payload.ConversationMetaRawJson))
        {
            try
            {
                using JsonDocument metaDoc = JsonDocument.Parse(payload.ConversationMetaRawJson);
                JsonElement root = metaDoc.RootElement;
                if (root.TryGetProperty("conversation", out JsonElement convEl))
                    root = convEl;

                if (root.TryGetProperty("annotations", out JsonElement annEl) && annEl.ValueKind == JsonValueKind.Object)
                    rpcTitle = LanguageServerClient.ReadJsonString(annEl, "title").Trim();
                if (string.IsNullOrWhiteSpace(rpcTitle) &&
                    root.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Object)
                    rpcTitle = LanguageServerClient.ReadJsonString(stEl, "summary").Trim();
                if (root.TryGetProperty("metadata", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.Object)
                    rpcParentId = LanguageServerClient.ReadJsonString(mEl, "parentConversationId").Trim();
            }
            catch { }
        }

        // Parse GetCascadeTrajectorySteps response.
        using (JsonDocument stepsDoc = JsonDocument.Parse(payload.StepsRawJson))
        {
            if (stepsDoc.RootElement.TryGetProperty("steps", out JsonElement stepsArr) &&
                stepsArr.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (JsonElement step in stepsArr.EnumerateArray())
                {
                    scan.TotalSteps++;
                    int stepIndex = idx++;
                    string stepType = LanguageServerClient.ReadJsonString(step, "type");
                    string stepStatus = LanguageServerClient.ReadJsonString(step, "status");
                    if (stepStatus == "CORTEX_STEP_STATUS_ERROR")
                        scan.ErrorSteps++;

                    DateTimeOffset? createdAt = null;
                    DateTimeOffset? completedAt = null;
                    JsonElement metaEl = default;
                    bool hasMeta = step.TryGetProperty("metadata", out metaEl) && metaEl.ValueKind == JsonValueKind.Object;

                    if (hasMeta)
                    {
                        createdAt = ParseIsoTimestamp(LanguageServerClient.ReadJsonString(metaEl, "createdAt"));
                        completedAt = ParseIsoTimestamp(LanguageServerClient.ReadJsonString(metaEl, "completedAt"))
                            ?? ParseIsoTimestamp(LanguageServerClient.ReadJsonString(metaEl, "finishedGeneratingAt"))
                            ?? createdAt;

                        if (createdAt != null)
                        {
                            scan.StepTimestampsByIdx[stepIndex] = createdAt;
                            if (scan.EarliestTimestamp == null || createdAt < scan.EarliestTimestamp)
                                scan.EarliestTimestamp = createdAt;
                        }
                        if (completedAt != null && (scan.LatestTimestamp == null || completedAt > scan.LatestTimestamp))
                            scan.LatestTimestamp = completedAt;

                        if (metaEl.TryGetProperty("modelInfo", out JsonElement mi) && mi.ValueKind == JsonValueKind.Object)
                        {
                            long maxTok = LanguageServerClient.ReadJsonInt64(mi, "maxTokens");
                            if (maxTok > 0 && maxTok <= 50_000_000)
                                scan.ContextWindowLimit = maxTok;

                            string miDisplay = LanguageServerClient.ReadJsonString(mi, "displayName").Trim();
                            if (miDisplay.Length == 0)
                                miDisplay = LanguageServerClient.ReadJsonString(mi, "modelName").Trim();
                            if (miDisplay.Length > 0)
                            {
                                string formatted = ModelNaming.FormatDisplayName(miDisplay);
                                scan.ModelCounts[formatted] = scan.ModelCounts.GetValueOrDefault(formatted) + 1;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(scan.RemoteCascadePath) &&
                            metaEl.TryGetProperty("sourceTrajectoryStepInfo", out JsonElement stsi) &&
                            stsi.ValueKind == JsonValueKind.Object)
                        {
                            string cidPath = LanguageServerClient.ReadJsonString(stsi, "cascadeId").Trim();
                            if (cidPath.Contains('/'))
                                scan.RemoteCascadePath = cidPath;
                        }

                        if (string.IsNullOrWhiteSpace(scan.ParentConversationId) &&
                            stepIndex == 0 &&
                            metaEl.TryGetProperty("sourceSteps", out JsonElement ssArr) &&
                            ssArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement ss in ssArr.EnumerateArray())
                            {
                                string srcConv = LanguageServerClient.ReadJsonString(ss, "conversationId").Trim();
                                if (srcConv.Length > 0)
                                {
                                    if (string.IsNullOrWhiteSpace(scan.RemoteCascadePath) && srcConv.Contains('/'))
                                        scan.RemoteCascadePath = srcConv;
                                    int slash = srcConv.LastIndexOf('/');
                                    scan.ParentConversationId = slash >= 0 && slash + 1 < srcConv.Length
                                        ? srcConv[(slash + 1)..]
                                        : srcConv;
                                    break;
                                }
                            }
                        }
                    }

                    if (stepType == "CORTEX_STEP_TYPE_USER_INPUT")
                    {
                        if (step.TryGetProperty("userInput", out JsonElement ui) && ui.ValueKind == JsonValueKind.Object)
                        {
                            string userText = LanguageServerClient.ReadJsonString(ui, "userResponse").Trim();
                            if (userText.Length == 0 && ui.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
                            {
                                StringBuilder sb = new();
                                foreach (JsonElement it in items.EnumerateArray())
                                {
                                    string t = LanguageServerClient.ReadJsonString(it, "text");
                                    if (t.Length > 0) sb.Append(t);
                                }
                                userText = sb.ToString().Trim();
                            }

                            if (userText.Length > 0)
                                scan.UserMessages.Add(new StepTextEntry(stepIndex, createdAt, userText, string.Empty));

                            if (ui.TryGetProperty("media", out JsonElement mediaArr) && mediaArr.ValueKind == JsonValueKind.Array)
                            {
                                int imgCount = 0;
                                List<string> existingPaths = [];
                                foreach (JsonElement m in mediaArr.EnumerateArray())
                                {
                                    string mime = LanguageServerClient.ReadJsonString(m, "mimeType");
                                    string uri = LanguageServerClient.ReadJsonString(m, "uri");
                                    string displayName = LanguageServerClient.ReadJsonString(m, "displayName");
                                    if (!ProtobufReader.IsImageMedia(mime, string.IsNullOrWhiteSpace(uri) ? displayName : uri))
                                        continue;

                                    imgCount++;
                                    string? normalized = NormalizeLocalFilePath(uri);
                                    if (!string.IsNullOrWhiteSpace(normalized) && File.Exists(normalized))
                                        existingPaths.Add(normalized);
                                }
                                if (imgCount > 0)
                                    scan.UserImagesByIdx[stepIndex] = new UserImageInfo(imgCount, existingPaths);
                            }
                        }
                    }
                    else if (stepType == "CORTEX_STEP_TYPE_PLANNER_RESPONSE")
                    {
                        scan.GenerationSteps++;
                        if (hasMeta && metaEl.TryGetProperty("modelUsage", out JsonElement mu) && mu.ValueKind == JsonValueKind.Object)
                        {
                            long newIn = LanguageServerClient.ReadJsonInt64(mu, "inputTokens");
                            long outTotal = LanguageServerClient.ReadJsonInt64(mu, "outputTokens");
                            long cacheHit = LanguageServerClient.ReadJsonInt64(mu, "cacheReadTokens");
                            long outThink = LanguageServerClient.ReadJsonInt64(mu, "thinkingOutputTokens");
                            if (newIn > 0 || cacheHit > 0 || outTotal > 0)
                            {
                                scan.MeasuredApiCalls++;
                                scan.TotalNewInput += newIn;
                                scan.TotalOutput += outTotal;
                                scan.TotalCacheHit += cacheHit;
                                scan.TotalReasoningOutput += outThink;
                                scan.LastContextTokens = newIn + cacheHit;
                            }
                        }

                        if (step.TryGetProperty("plannerResponse", out JsonElement pr) && pr.ValueKind == JsonValueKind.Object)
                        {
                            string resp = LanguageServerClient.ReadJsonString(pr, "modifiedResponse").Trim();
                            if (resp.Length == 0)
                                resp = LanguageServerClient.ReadJsonString(pr, "response").Trim();
                            if (resp.Length > 0)
                                scan.AssistantMessages.Add(new StepTextEntry(stepIndex, createdAt, resp, string.Empty));

                            string thinking = LanguageServerClient.ReadJsonString(pr, "thinking").Trim();
                            if (thinking.Length == 0)
                                thinking = LanguageServerClient.ReadJsonString(pr, "rawThinking").Trim();
                            if (thinking.Length > 0)
                                scan.ReasoningEntries.Add(new ReasoningEntry(stepIndex, createdAt, thinking));

                            if (pr.TryGetProperty("toolCalls", out JsonElement tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement tc in tcArr.EnumerateArray())
                                {
                                    string tcName = LanguageServerClient.ReadJsonString(tc, "name");
                                    if (!tcName.Equals("send_message", StringComparison.OrdinalIgnoreCase)) continue;
                                    string argsJson = LanguageServerClient.ReadJsonString(tc, "argumentsJson");
                                    if (ProtobufReader.TryParseSendMessageArguments(argsJson, out ProtobufReader.SendMessageCall call))
                                        scan.SubagentSendMessages.Add(new StepTextEntry(stepIndex, createdAt, call.Message, call.Recipient));
                                }
                            }
                        }
                    }
                    else if (stepType == "CORTEX_STEP_TYPE_SYSTEM_MESSAGE")
                    {
                        if (step.TryGetProperty("systemMessage", out JsonElement sm) && sm.ValueKind == JsonValueKind.Object)
                        {
                            string eventType = LanguageServerClient.ReadJsonString(sm, "eventType").Trim();
                            string rawMessage = LanguageServerClient.ReadJsonString(sm, "message").Trim();
                            string title = string.Empty;
                            string cleanAgentMsg = string.Empty;

                            if (sm.TryGetProperty("renderInfo", out JsonElement ri) && ri.ValueKind == JsonValueKind.Object)
                                title = LanguageServerClient.ReadJsonString(ri, "title").Trim();

                            if (sm.TryGetProperty("agentMessage", out JsonElement am) && am.ValueKind == JsonValueKind.Object)
                            {
                                cleanAgentMsg = LanguageServerClient.ReadJsonString(am, "content").Trim();
                                if (string.IsNullOrWhiteSpace(title) &&
                                    am.TryGetProperty("title", out JsonElement amTitle) && amTitle.ValueKind == JsonValueKind.String)
                                    title = amTitle.GetString()?.Trim() ?? string.Empty;
                            }

                            if (eventType.Equals("agent_message", StringComparison.OrdinalIgnoreCase))
                            {
                                if (cleanAgentMsg.Length == 0 && rawMessage.Length > 0)
                                    cleanAgentMsg = ProtobufReader.ExtractContentFromMessageEnvelope(rawMessage);
                                if (cleanAgentMsg.Length > 0)
                                    scan.AgentMessages.Add(new StepTextEntry(stepIndex, createdAt, cleanAgentMsg, FormatAgentSenderLabel(title)));
                            }
                            else if (rawMessage.Length > 0)
                            {
                                if (eventType.Equals("fork_notice", StringComparison.OrdinalIgnoreCase) &&
                                    string.IsNullOrWhiteSpace(scan.ForkParentConversationId))
                                {
                                    scan.ForkParentConversationId = ExtractForkParentId(rawMessage);
                                }
                                string subtitle = string.IsNullOrWhiteSpace(eventType) ? "Sistem" : eventType;
                                scan.InjectedEntries.Add(new StepTextEntry(stepIndex, createdAt, rawMessage, subtitle));
                            }
                        }
                    }
                    else if (stepType == "CORTEX_STEP_TYPE_CHECKPOINT")
                    {
                        scan.SummarySteps++;
                        if (step.TryGetProperty("checkpoint", out JsonElement cp) && cp.ValueKind == JsonValueKind.Object)
                        {
                            string sumText = LanguageServerClient.ReadJsonString(cp, "sessionSummary").Trim();
                            if (sumText.Length > 0)
                                scan.SummaryEntries.Add(new StepTextEntry(stepIndex, createdAt, sumText, string.Empty));
                        }
                    }
                    else if (IsNonToolSystemStep(stepType))
                    {
                        if (stepType == "CORTEX_STEP_TYPE_ERROR_MESSAGE" && stepStatus != "CORTEX_STEP_STATUS_ERROR")
                            scan.ErrorSteps++;
                    }
                    else
                    {
                        string toolName = string.Empty;
                        if (hasMeta && metaEl.TryGetProperty("toolCall", out JsonElement tcEl) && tcEl.ValueKind == JsonValueKind.Object)
                            toolName = LanguageServerClient.ReadJsonString(tcEl, "name").Trim();
                        if (toolName.Length == 0)
                            toolName = FormatStepTypeAsToolName(stepType);
                        RecordToolEvent(scan, stepIndex, toolName);

                        if (toolName.Equals("send_message", StringComparison.OrdinalIgnoreCase) &&
                            stepStatus != "CORTEX_STEP_STATUS_ERROR" &&
                            step.TryGetProperty("generic", out JsonElement genEl) &&
                            genEl.ValueKind == JsonValueKind.Object)
                        {
                            (string msg, string recipient) = ExtractRpcGenericSendMessage(genEl);
                            if (msg.Length > 0 &&
                                !scan.SubagentSendMessages.Any(x => x.StepIndex >= stepIndex - 2 && x.Text.Trim() == msg))
                            {
                                scan.SubagentSendMessages.Add(new StepTextEntry(stepIndex, createdAt, msg, recipient));
                            }
                        }
                    }
                }
            }
        }

        // Parse GetCascadeTrajectoryGeneratorMetadata for model names.
        if (!string.IsNullOrWhiteSpace(payload.GeneratorMetadataRawJson))
        {
            try
            {
                using JsonDocument gmDoc = JsonDocument.Parse(payload.GeneratorMetadataRawJson);
                if (gmDoc.RootElement.TryGetProperty("generatorMetadata", out JsonElement gmArr) &&
                    gmArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement gm in gmArr.EnumerateArray())
                    {
                        if (!gm.TryGetProperty("plannerConfig", out JsonElement pc) || pc.ValueKind != JsonValueKind.Object)
                            continue;

                        string rawModel = LanguageServerClient.ReadJsonString(pc, "modelName").Trim();
                        if (rawModel.Length == 0)
                            rawModel = LanguageServerClient.ReadJsonString(pc, "planModel").Trim();
                        if (rawModel.Length == 0 || rawModel.StartsWith("MODEL_PLACEHOLDER_", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string formatted = ModelNaming.FormatDisplayName(rawModel);
                        scan.ModelCounts[formatted] = scan.ModelCounts.GetValueOrDefault(formatted) + 1;
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Optional RPC generatorMetadata parse failed: {ex.Message}", isRun: IsLogEnabled);
            }
        }

        return scan;
    }

    static void SupplementMissingTextFromFts(string summariesPath, string conversationId, StepScanResult scan)
    {
        try
        {
            List<IndexedMessage> ftsMessages = ReadFtsMessages(summariesPath, conversationId);
            if (ftsMessages.Count == 0) return;

            HashSet<int> existingUserSteps = scan.UserMessages.Select(m => m.StepIndex).ToHashSet();
            HashSet<int> existingAssistantSteps = scan.AssistantMessages.Select(m => m.StepIndex).ToHashSet();

            foreach (IndexedMessage fts in ftsMessages)
            {
                if (string.IsNullOrWhiteSpace(fts.Text)) continue;
                scan.StepTimestampsByIdx.TryGetValue(fts.StepIndex, out DateTimeOffset? ts);

                if (fts.Kind == CompactMessageKind.User && existingUserSteps.Add(fts.StepIndex))
                    scan.UserMessages.Add(new StepTextEntry(fts.StepIndex, ts, fts.Text.Trim(), string.Empty));
                else if (fts.Kind == CompactMessageKind.Assistant && existingAssistantSteps.Add(fts.StepIndex))
                    scan.AssistantMessages.Add(new StepTextEntry(fts.StepIndex, ts, fts.Text.Trim(), string.Empty));
            }
        }
        catch (Exception ex)
        {
            Log($"Optional FTS supplement skipped: {ex.Message}", isRun: IsLogEnabled);
        }
    }

    static SummaryRow? TryReadSummary(string summariesPath, string conversationId)
    {
        if (!File.Exists(summariesPath)) return null;
        try
        {
            using NativeSqlite db = NativeSqlite.OpenReadOnly(summariesPath);
            using NativeSqlite.SqliteStatement stmt = db.Prepare(
                "SELECT title, last_user_input_time, last_modified_time, step_count, workspace_uris, parent_conversation_id, agent_name, status, killed, nesting_depth FROM conversation_summaries WHERE conversation_id = ?;",
                conversationId);

            if (stmt.Read())
            {
                string title = stmt.GetText(0).Trim();
                DateTimeOffset? lastUser = ParseIsoTimestamp(stmt.GetText(1));
                DateTimeOffset? lastModified = ParseIsoTimestamp(stmt.GetText(2));
                int stepCount = checked((int)stmt.GetInt64(3));
                string workspace = ParseFirstWorkspacePath(stmt.GetText(4));
                string parentId = stmt.GetText(5).Trim();
                string agentName = stmt.GetText(6).Trim();
                string status = stmt.GetText(7).Trim();
                bool killed = stmt.GetInt64(8) != 0;
                int nestingDepth = checked((int)stmt.GetInt64(9));

                if (parentId.Length == 0)
                    parentId = TryReadParentTable(db, conversationId);

                return new SummaryRow(title, lastUser, lastModified, stepCount, workspace, parentId, agentName, status, killed, nestingDepth);
            }

            // /btw and side chats may not have a row in conversation_summaries, only in conversation_parents.
            string sideParent = TryReadParentTable(db, conversationId);
            if (sideParent.Length > 0)
                return new SummaryRow(string.Empty, null, null, 0, string.Empty, sideParent, string.Empty, string.Empty, false, 0);

            return null;
        }
        catch (Exception ex)
        {
            Log($"Optional summary lookup failed for {conversationId}: {ex.Message}", isRun: IsLogEnabled);
            return null;
        }
    }

    static string? TryReadTitle(string summariesPath, string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !File.Exists(summariesPath)) return null;
        try
        {
            using NativeSqlite db = NativeSqlite.OpenReadOnly(summariesPath);
            using NativeSqlite.SqliteStatement stmt = db.Prepare(
                "SELECT title, agent_name FROM conversation_summaries WHERE conversation_id = ?;",
                conversationId);
            if (!stmt.Read()) return null;
            string title = stmt.GetText(0).Trim();
            if (title.Length > 0) return title;
            string agent = stmt.GetText(1).Trim();
            return agent.Length > 0 ? $"Alt Ajan: {agent}" : null;
        }
        catch
        {
            return null;
        }
    }

    static List<KeyValuePair<string, string>> BuildExtraMetadata(
        string conversationId,
        StepScanResult scan,
        SummaryRow? summary,
        string parentId,
        string? parentTitle,
        string rootId,
        string agentName,
        string subagentRole,
        bool isRemote,
        bool isSubagent,
        bool isBtwSideChat,
        bool isForked,
        string dataSourceLabel)
    {
        List<KeyValuePair<string, string>> extra = [];

        if (!string.IsNullOrWhiteSpace(parentTitle))
            extra.Add(new("Üst Sohbet Başlığı", parentTitle));

        if (!string.IsNullOrWhiteSpace(rootId) &&
            !rootId.Equals(parentId, StringComparison.OrdinalIgnoreCase) &&
            !rootId.Equals(conversationId, StringComparison.OrdinalIgnoreCase))
        {
            extra.Add(new("Kök Sohbet UUID", $"`{rootId}`"));
        }

        string chatKind = (isSubagent, isRemote, isBtwSideChat, isForked) switch
        {
            (true, true, _, _) => "Alt Ajan (Uzak / CloudProxy)",
            (true, false, _, _) => "Alt Ajan (Yerel)",
            (_, _, true, _) => "Yan Sohbet (/btw)",
            (_, _, _, true) => "Dallanmış Sohbet (Fork)",
            (_, true, _, _) => "Uzak Sohbet (CloudProxy)",
            _ => "Yerel Sohbet"
        };
        extra.Add(new("Sohbet Türü", chatKind));

        string location = isRemote
            ? (!string.IsNullOrWhiteSpace(scan.RemoteCascadePath)
                ? $"Uzak (CloudProxy · `{scan.RemoteCascadePath}`)"
                : "Uzak (CloudProxy)")
            : "Yerel";
        extra.Add(new("Konum", location));

        if (!string.IsNullOrWhiteSpace(dataSourceLabel))
            extra.Add(new("Veri Kaynağı", dataSourceLabel));

        if (isSubagent)
        {
            string roleDesc = !string.IsNullOrWhiteSpace(subagentRole) && !string.IsNullOrWhiteSpace(agentName) &&
                              !subagentRole.Contains(agentName, StringComparison.OrdinalIgnoreCase)
                ? $"{subagentRole} (`{agentName}`)"
                : (!string.IsNullOrWhiteSpace(subagentRole) ? subagentRole : $"`{agentName}`");
            if (!string.IsNullOrWhiteSpace(roleDesc) && roleDesc != "``")
                extra.Add(new("Alt Ajan Rolü", roleDesc));
        }

        if (scan.BranchStepIndex > 0)
            extra.Add(new("Dallanma Noktası", $"{scan.BranchStepIndex}. adım"));

        int totalImages = scan.UserImagesByIdx.Values.Sum(v => v.Count);
        if (totalImages > 0)
            extra.Add(new("Gönderilen Resim", $"{totalImages} resim"));

        if (scan.ErrorSteps > 0)
            extra.Add(new("Hata Adımı", $"{scan.ErrorSteps} hata adımı"));

        if (summary?.Killed == true)
            extra.Add(new("Durum", "Sonlandırıldı"));
        else if (!string.IsNullOrWhiteSpace(summary?.Status) &&
                 summary.Value.Status.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            extra.Add(new("Durum", "Çalışıyor"));

        return extra;
    }

    static bool IsRemoteCascade(string remoteCascadePath, string effectiveCascadeId, bool hasLocalDb)
    {
        if (!hasLocalDb) return true;
        return remoteCascadePath.Contains("remote", StringComparison.OrdinalIgnoreCase) ||
               effectiveCascadeId.Contains("remote", StringComparison.OrdinalIgnoreCase);
    }

    static (string Message, string Recipient) ExtractRpcGenericSendMessage(JsonElement genericEl)
    {
        foreach (string argsProp in new[] { "args", "arguments" })
        {
            if (genericEl.TryGetProperty(argsProp, out JsonElement argsEl) && argsEl.ValueKind == JsonValueKind.Object)
            {
                string msg = LanguageServerClient.ReadJsonString(argsEl, "Message").Trim();
                if (msg.Length == 0) msg = LanguageServerClient.ReadJsonString(argsEl, "message").Trim();
                string recipient = LanguageServerClient.ReadJsonString(argsEl, "Recipient").Trim();
                if (recipient.Length == 0) recipient = LanguageServerClient.ReadJsonString(argsEl, "recipient").Trim();
                if (msg.Length > 0) return (msg, recipient);
            }
        }

        if (genericEl.TryGetProperty("result", out JsonElement resEl) &&
            resEl.ValueKind == JsonValueKind.Object &&
            resEl.TryGetProperty("stepRenderInfo", out JsonElement sri) &&
            sri.ValueKind == JsonValueKind.Object)
        {
            string md = LanguageServerClient.ReadJsonString(sri, "markdown").Trim();
            if (md.Length > 0)
                return (StripBlockquotePrefix(md), LanguageServerClient.ReadJsonString(sri, "title").Trim());
        }

        return (string.Empty, string.Empty);
    }

    static string StripBlockquotePrefix(string markdown)
    {
        string[] lines = markdown.ReplaceLineEndings("\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.StartsWith("> ", StringComparison.Ordinal))
                lines[i] = line[2..];
            else if (line == ">")
                lines[i] = string.Empty;
        }
        return string.Join('\n', lines).Trim();
    }

    static string ExtractForkParentId(string rawForkNotice)
    {
        const string marker = "(ID: ";
        int start = rawForkNotice.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return string.Empty;
        start += marker.Length;
        int end = rawForkNotice.IndexOf(')', start);
        if (end <= start) return string.Empty;
        string candidate = rawForkNotice[start..end].Trim();
        return Guid.TryParse(candidate, out Guid g) ? g.ToString("D") : candidate;
    }

    static string TryReadParentTable(NativeSqlite db, string conversationId)
    {
        try
        {
            using NativeSqlite.SqliteStatement parentStmt = db.Prepare(
                "SELECT parent_id FROM conversation_parents WHERE conversation_id = ?;",
                conversationId);
            return parentStmt.Read() ? parentStmt.GetText(0).Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    static List<IndexedMessage> ReadFtsMessages(string path, string conversationId)
    {
        using NativeSqlite db = NativeSqlite.OpenReadOnly(path);
        using NativeSqlite.SqliteStatement stmt = db.Prepare(
            "SELECT c1, c8, c9, c10, c13, c14 FROM conversations_fts_content WHERE c0 = ? AND c1 >= 0 ORDER BY c1;",
            conversationId);

        List<IndexedMessage> messages = [];
        while (stmt.Read())
        {
            string userOffsets = stmt.GetText(1);
            string assistantOffsets = stmt.GetText(2);
            string userBody = stmt.GetText(4);
            string assistantBody = stmt.GetText(5);

            messages.AddRange(ReadBody(userBody, userOffsets, CompactMessageKind.User));
            messages.AddRange(ReadBody(assistantBody, assistantOffsets, CompactMessageKind.Assistant));
        }

        return messages.OrderBy(m => m.StepIndex).ToList();
    }

    static IEnumerable<IndexedMessage> ReadBody(string body, string offsetsJson, CompactMessageKind kind)
    {
        if (body.Length == 0 || offsetsJson.Length == 0) yield break;
        byte[] bodyBytes = StrictUtf8.GetBytes(body);
        List<StepOffset> offsets = ParseOffsets(offsetsJson)
            .Where(offset => offset.ByteOffset >= 0 && offset.ByteOffset < bodyBytes.Length)
            .OrderBy(offset => offset.ByteOffset)
            .ThenBy(offset => offset.StepIndex)
            .ToList();

        for (int index = 0; index < offsets.Count; index++)
        {
            StepOffset offset = offsets[index];
            int end = bodyBytes.Length;
            for (int next = index + 1; next < offsets.Count; next++)
            {
                if (offsets[next].ByteOffset > offset.ByteOffset)
                {
                    end = offsets[next].ByteOffset;
                    break;
                }
            }
            if (end <= offset.ByteOffset) continue;

            string text = StrictUtf8.GetString(bodyBytes, offset.ByteOffset, end - offset.ByteOffset);
            if (kind == CompactMessageKind.User || !string.IsNullOrWhiteSpace(text))
                yield return new IndexedMessage(offset.StepIndex, kind, text);
        }
    }

    static List<StepOffset> ParseOffsets(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        List<StepOffset> offsets = [];
        foreach (JsonElement pair in doc.RootElement.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2) continue;
            offsets.Add(new StepOffset(pair[0].GetInt32(), pair[1].GetInt32()));
        }
        return offsets;
    }

    static void RecordToolEvent(StepScanResult scan, int stepIndex, string toolName)
    {
        scan.ToolCallSteps++;
        scan.ToolNameCounts[toolName] = scan.ToolNameCounts.GetValueOrDefault(toolName) + 1;
        scan.ToolEvents.Add(new ToolEvent(stepIndex, toolName));
    }

    static bool IsNonToolSystemStep(string stepType) =>
        stepType is "CORTEX_STEP_TYPE_ERROR_MESSAGE"
            or "CORTEX_STEP_TYPE_CONVERSATION_HISTORY"
            or "CORTEX_STEP_TYPE_EPHEMERAL_MESSAGE"
            or "CORTEX_STEP_TYPE_KNOWLEDGE_ARTIFACTS"
            or "CORTEX_STEP_TYPE_TASK_BOUNDARY"
            or "CORTEX_STEP_TYPE_NOTIFY_USER"
            or "";

    static string FormatStepTypeAsToolName(string stepType)
    {
        const string prefix = "CORTEX_STEP_TYPE_";
        if (stepType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return stepType[prefix.Length..].ToLowerInvariant();
        return string.IsNullOrWhiteSpace(stepType) ? "tool" : stepType.ToLowerInvariant();
    }

    static string FormatAgentSenderLabel(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "Üst Ajan";
        string trimmed = rawTitle.Trim();
        if (trimmed.Equals("Message from Parent Agent", StringComparison.OrdinalIgnoreCase))
            return "Üst Ajan";
        const string prefix = "Message from ";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return trimmed[prefix.Length..].Trim();
        return trimmed;
    }

    static string ResolveTitle(
        string conversationId,
        string? summaryTitle,
        string? rpcTitle,
        bool isSubagent,
        string agentName,
        string subagentRole,
        List<CompactMessage> messages)
    {
        if (!string.IsNullOrWhiteSpace(summaryTitle) &&
            !summaryTitle.Equals(conversationId, StringComparison.OrdinalIgnoreCase))
            return summaryTitle.Trim();

        if (!string.IsNullOrWhiteSpace(rpcTitle) &&
            !rpcTitle.Equals(conversationId, StringComparison.OrdinalIgnoreCase))
            return rpcTitle.Trim();

        if (isSubagent)
        {
            if (!string.IsNullOrWhiteSpace(subagentRole))
            {
                return !string.IsNullOrWhiteSpace(agentName) &&
                       !subagentRole.Contains(agentName, StringComparison.OrdinalIgnoreCase)
                    ? $"{subagentRole} ({agentName})"
                    : subagentRole;
            }
            if (!string.IsNullOrWhiteSpace(agentName))
                return $"Alt Ajan ({agentName})";
        }

        CompactMessage? first = messages.FirstOrDefault(m => m.Kind == CompactMessageKind.User && m.Text.Length > 0)
            ?? messages.FirstOrDefault(m => m.Kind == CompactMessageKind.Assistant && m.Text.Length > 0);
        if (first != null)
        {
            string line = first.Text.ReplaceLineEndings(" ").Trim();
            while (line.Contains("  ", StringComparison.Ordinal))
                line = line.Replace("  ", " ", StringComparison.Ordinal);
            if (line.Length > 64) line = line[..64].Trim();
            if (line.Length > 0) return line;
        }

        return conversationId;
    }

    static IReadOnlyList<string> BuildRpcSourcePaths(LanguageServerClient.RpcConversationPayload payload) =>
        [$"Antigravity Language Server RPC ({payload.EndpointAddress} · {payload.EffectiveCascadeId})"];

    static string ResolveSummariesPath(string conversationPath, string defaultSummariesPath)
    {
        try
        {
            string? convDir = Path.GetDirectoryName(conversationPath);
            string? parentDir = convDir != null ? Path.GetDirectoryName(convDir) : null;
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                string candidate = Path.Combine(parentDir, "conversation_summaries.db");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return defaultSummariesPath;
    }

    static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return string.Empty;
    }

    static DateTimeOffset? ParseIsoTimestamp(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
            ? parsed.ToLocalTime()
            : null;

    static string ParseFirstWorkspacePath(string workspaceUrisJson)
    {
        if (string.IsNullOrWhiteSpace(workspaceUrisJson)) return string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(workspaceUrisJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return string.Empty;
            foreach (JsonElement elem in doc.RootElement.EnumerateArray())
            {
                string? raw = elem.GetString();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string? normalized = NormalizeLocalFilePath(raw);
                if (!string.IsNullOrWhiteSpace(normalized)) return normalized;
            }
        }
        catch { }
        return string.Empty;
    }

    static string? NormalizeLocalFilePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        string trimmed = rawPath.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            string unescaped = Uri.UnescapeDataString(uri.AbsolutePath);
            if (unescaped.Length >= 3 && unescaped[0] == '/' && unescaped[2] == ':')
                unescaped = char.ToUpperInvariant(unescaped[1]) + unescaped[2..];
            return unescaped.Replace('/', Path.DirectorySeparatorChar);
        }
        return trimmed.Replace('/', Path.DirectorySeparatorChar);
    }

    readonly record struct StepOffset(int StepIndex, int ByteOffset);
    readonly record struct IndexedMessage(int StepIndex, CompactMessageKind Kind, string Text);
    readonly record struct StepTextEntry(int StepIndex, DateTimeOffset? Timestamp, string Text, string Subtitle);
    readonly record struct ReasoningEntry(int StepIndex, DateTimeOffset? Timestamp, string Text);
    readonly record struct ToolEvent(int StepIndex, string ToolName);
    readonly record struct UserImageInfo(int Count, IReadOnlyList<string> ExistingPaths);
    readonly record struct SummaryRow(
        string Title,
        DateTimeOffset? LastUserInput,
        DateTimeOffset? LastModified,
        int StepCount,
        string WorkspacePath,
        string ParentConversationId,
        string AgentName,
        string Status,
        bool Killed,
        int NestingDepth);

    sealed class StepScanResult
    {
        public int TotalSteps;
        public int GenerationSteps;
        public int ToolCallSteps;
        public int SummarySteps;
        public int ErrorSteps;
        public int TrajectoryType;
        public int BranchStepIndex;

        public string ParentConversationId = string.Empty;
        public string RootConversationId = string.Empty;
        public string ForkParentConversationId = string.Empty;
        public string RemoteCascadePath = string.Empty;
        public string WorkspacePath = string.Empty;
        public string SubagentType = string.Empty;
        public string SubagentRole = string.Empty;

        public DateTimeOffset? EarliestTimestamp;
        public DateTimeOffset? LatestTimestamp;
        public Dictionary<int, DateTimeOffset?> StepTimestampsByIdx { get; } = [];
        public Dictionary<int, UserImageInfo> UserImagesByIdx { get; } = [];

        public List<StepTextEntry> UserMessages { get; } = [];
        public List<StepTextEntry> AssistantMessages { get; } = [];
        public List<StepTextEntry> AgentMessages { get; } = [];
        public List<StepTextEntry> SubagentSendMessages { get; } = [];
        public List<StepTextEntry> InjectedEntries { get; } = [];
        public List<StepTextEntry> SummaryEntries { get; } = [];

        public int MeasuredApiCalls;
        public long TotalNewInput;
        public long TotalOutput;
        public long TotalCacheHit;
        public long TotalReasoningOutput;
        public long LastContextTokens;
        public long? ContextWindowLimit;

        public Dictionary<string, int> ModelCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ToolNameCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ToolEvent> ToolEvents { get; } = [];
        public List<ReasoningEntry> ReasoningEntries { get; } = [];
    }
}
