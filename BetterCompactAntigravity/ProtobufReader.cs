using System.Text;
using System.Text.Json;

namespace BetterCompactAntigravity;

/// <summary>
/// Minimal zero-dependency protobuf wire reader for Antigravity step payloads,
/// metadata, tool calls, reasoning blocks, checkpoints, and generation metadata.
/// </summary>
static class ProtobufReader
{
    internal readonly record struct StepUsage(long NewInput, long OutputTotal, long CacheHit, long OutputResponse, long OutputThinking)
    {
        public bool HasUsage => NewInput > 0 || CacheHit > 0 || OutputTotal > 0;
    }

    internal readonly record struct StepTimestamps(DateTimeOffset? CreatedAt, DateTimeOffset? CompletedAt);

    internal readonly record struct GenMetadataInfo(string? ModelDisplay, string? ModelSlug, long? ContextLimit);

    internal readonly record struct SendMessageCall(string Recipient, string Message);

    internal readonly record struct UserStepData(string Text, List<string> ImagePaths);

    internal readonly record struct PlannerStepData(string ResponseText, string? ReasoningText, List<SendMessageCall> SendMessages);

    internal readonly record struct SystemMessageData(string EventType, string RawMessage, string CleanAgentMessage, string SenderId, string Title);

    internal readonly record struct TrajectoryMetadataInfo(
        string ParentConversationId,
        string RootConversationId,
        string WorkspaceUri,
        string SubagentType,
        string SubagentRole,
        string SubagentPrompt);

    internal readonly record struct ParentReferenceInfo(
        string ParentConversationId,
        int BranchStepIndex);

    /// <summary>Extracts created (f1) and completed (f8/f7/f32) timestamps from a step metadata blob.</summary>
    public static StepTimestamps ExtractTimestamps(ReadOnlySpan<byte> metadata)
    {
        DateTimeOffset? created = null;
        DateTimeOffset? completed = null;

        int pos = 0;
        while (TryReadField(metadata, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2) continue;
            if (field == 1)
            {
                created ??= ParseTimestamp(bytes);
            }
            else if (field is 8 or 7 or 32)
            {
                DateTimeOffset? ts = ParseTimestamp(bytes);
                if (ts != null && (completed == null || ts > completed))
                    completed = ts;
            }
        }

        return new StepTimestamps(created, completed ?? created);
    }

    /// <summary>Extracts per-step token usage from metadata.f9 on planner steps (step_type = 15).</summary>
    public static StepUsage ExtractStepUsage(ReadOnlySpan<byte> metadata)
    {
        int pos = 0;
        while (TryReadField(metadata, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType == 2 && field == 9)
                return ParseUsageBlock(bytes);
        }
        return default;
    }

    /// <summary>Extracts the invoked tool name from metadata.f4.f2 on tool steps.</summary>
    public static string? ExtractToolName(ReadOnlySpan<byte> metadata)
    {
        int pos = 0;
        while (TryReadField(metadata, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || field != 4) continue;
            int innerPos = 0;
            while (TryReadField(bytes, ref innerPos, out int innerField, out int innerWire, out _, out ReadOnlySpan<byte> innerBytes))
            {
                if (innerWire == 2 && innerField == 2 && innerBytes.Length > 0)
                    return Encoding.UTF8.GetString(innerBytes).Trim();
            }
        }
        return null;
    }

    /// <summary>Extracts user text (f19.f2 or f19.f3[].f1) and image media paths (f19.f9) from a user step payload (step_type = 14).</summary>
    public static UserStepData ExtractUserStep(ReadOnlySpan<byte> stepPayload)
    {
        string userResponse = string.Empty;
        List<string> itemTexts = [];
        List<string> imagePaths = [];

        int pos = 0;
        while (TryReadField(stepPayload, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || field != 19) continue;
            int innerPos = 0;
            while (TryReadField(bytes, ref innerPos, out int innerField, out int innerWire, out _, out ReadOnlySpan<byte> innerBytes))
            {
                if (innerWire != 2 || innerBytes.Length == 0) continue;

                if (innerField == 2)
                {
                    userResponse = Encoding.UTF8.GetString(innerBytes);
                }
                else if (innerField == 3)
                {
                    string? itemText = ExtractFirstStringField(innerBytes, targetField: 1);
                    if (!string.IsNullOrEmpty(itemText))
                        itemTexts.Add(itemText);
                }
                else if (innerField == 9)
                {
                    string mime = string.Empty;
                    string path = string.Empty;
                    int mediaPos = 0;
                    while (TryReadField(innerBytes, ref mediaPos, out int mediaField, out int mediaWire, out _, out ReadOnlySpan<byte> mediaBytes))
                    {
                        if (mediaWire != 2 || mediaBytes.Length == 0) continue;
                        if (mediaField == 1) mime = Encoding.UTF8.GetString(mediaBytes).Trim();
                        else if (mediaField == 5) path = Encoding.UTF8.GetString(mediaBytes).Trim();
                    }

                    if (IsImageMedia(mime, path))
                        imagePaths.Add(path);
                }
            }
        }

        string text = !string.IsNullOrWhiteSpace(userResponse)
            ? userResponse
            : string.Concat(itemTexts);

        return new UserStepData(text.Trim(), imagePaths);
    }

    /// <summary>Extracts assistant response text (f20.f8 / f20.f1), reasoning (f20.f3), and send_message tool calls (f20.f7) from step_type = 15.</summary>
    public static PlannerStepData ExtractPlannerStep(ReadOnlySpan<byte> stepPayload)
    {
        string? response = null;
        string? modifiedResponse = null;
        string? reasoning = null;
        List<SendMessageCall> sendMessages = [];

        int pos = 0;
        while (TryReadField(stepPayload, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || field != 20) continue;
            int innerPos = 0;
            while (TryReadField(bytes, ref innerPos, out int innerField, out int innerWire, out _, out ReadOnlySpan<byte> innerBytes))
            {
                if (innerWire != 2 || innerBytes.Length == 0) continue;
                switch (innerField)
                {
                    case 1:
                        response = Encoding.UTF8.GetString(innerBytes).Trim();
                        break;
                    case 8:
                        modifiedResponse = Encoding.UTF8.GetString(innerBytes).Trim();
                        break;
                    case 3:
                        string think = Encoding.UTF8.GetString(innerBytes).Trim();
                        if (think.Length > 0) reasoning = think;
                        break;
                    case 7:
                        if (TryExtractSendMessageToolCall(innerBytes, out SendMessageCall sendCall))
                            sendMessages.Add(sendCall);
                        break;
                }
            }
        }

        string finalResponse = !string.IsNullOrWhiteSpace(modifiedResponse)
            ? modifiedResponse
            : (response ?? string.Empty);

        return new PlannerStepData(finalResponse, reasoning, sendMessages);
    }

    /// <summary>Extracts system message fields (f114) from step_type = 101, including agent_message payloads for subagents.</summary>
    public static SystemMessageData ExtractSystemMessage(ReadOnlySpan<byte> stepPayload)
    {
        string eventType = string.Empty;
        string rawMessage = string.Empty;
        string cleanAgentMessage = string.Empty;
        string senderId = string.Empty;
        string title = string.Empty;

        int pos = 0;
        while (TryReadField(stepPayload, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || field != 114) continue;
            int innerPos = 0;
            while (TryReadField(bytes, ref innerPos, out int innerField, out int innerWire, out _, out ReadOnlySpan<byte> innerBytes))
            {
                if (innerWire != 2 || innerBytes.Length == 0) continue;
                switch (innerField)
                {
                    case 1:
                        rawMessage = Encoding.UTF8.GetString(innerBytes).Trim();
                        break;
                    case 2:
                        string? renderTitle = ExtractFirstStringField(innerBytes, targetField: 1);
                        if (!string.IsNullOrWhiteSpace(renderTitle))
                            title = renderTitle.Trim();
                        break;
                    case 3:
                        eventType = Encoding.UTF8.GetString(innerBytes).Trim();
                        break;
                    case 4:
                        int amPos = 0;
                        while (TryReadField(innerBytes, ref amPos, out int amField, out int amWire, out _, out ReadOnlySpan<byte> amBytes))
                        {
                            if (amWire != 2 || amBytes.Length == 0) continue;
                            if (amField == 3) senderId = Encoding.UTF8.GetString(amBytes).Trim();
                            else if (amField == 4) cleanAgentMessage = Encoding.UTF8.GetString(amBytes).Trim();
                            else if (amField == 10 && string.IsNullOrWhiteSpace(title))
                            {
                                string? amTitle = ExtractFirstStringField(amBytes, targetField: 1);
                                if (!string.IsNullOrWhiteSpace(amTitle))
                                    title = amTitle.Trim();
                            }
                        }
                        break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(cleanAgentMessage) &&
            eventType.Equals("agent_message", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(rawMessage))
        {
            cleanAgentMessage = ExtractContentFromMessageEnvelope(rawMessage);
        }

        return new SystemMessageData(eventType, rawMessage, cleanAgentMessage, senderId, title);
    }

    /// <summary>Extracts checkpoint session summary text (f30.f5) from step_type = 23.</summary>
    public static string? ExtractCheckpointSummary(ReadOnlySpan<byte> stepPayload)
    {
        int pos = 0;
        while (TryReadField(stepPayload, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || field != 30) continue;
            int innerPos = 0;
            while (TryReadField(bytes, ref innerPos, out int innerField, out int innerWire, out _, out ReadOnlySpan<byte> innerBytes))
            {
                if (innerWire == 2 && innerField == 5 && innerBytes.Length > 0)
                {
                    string summary = Encoding.UTF8.GetString(innerBytes).Trim();
                    if (summary.Length > 0) return summary;
                }
            }
        }
        return null;
    }

    /// <summary>Extracts parent ID, workspace URI, and subagent role/prompt from trajectory_metadata_blob.</summary>
    public static TrajectoryMetadataInfo ExtractTrajectoryMetadata(ReadOnlySpan<byte> blob)
    {
        string parentId = string.Empty;
        string rootId = string.Empty;
        string workspaceUri = string.Empty;
        string fallbackWorkspaceUri = string.Empty;
        string subagentType = string.Empty;
        string subagentRole = string.Empty;
        string subagentPrompt = string.Empty;

        int pos = 0;
        while (TryReadField(blob, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || bytes.Length == 0) continue;
            switch (field)
            {
                case 1:
                    if (string.IsNullOrWhiteSpace(fallbackWorkspaceUri))
                        fallbackWorkspaceUri = ExtractFirstStringField(bytes, targetField: 1) ?? string.Empty;
                    break;
                case 5:
                    parentId = Encoding.UTF8.GetString(bytes).Trim();
                    break;
                case 6:
                    rootId = Encoding.UTF8.GetString(bytes).Trim();
                    break;
                case 7:
                    if (string.IsNullOrWhiteSpace(workspaceUri))
                        workspaceUri = Encoding.UTF8.GetString(bytes).Trim();
                    break;
                case 8:
                    int subPos = 0;
                    while (TryReadField(bytes, ref subPos, out int sf, out int sw, out _, out ReadOnlySpan<byte> sb))
                    {
                        if (sw != 2 || sb.Length == 0) continue;
                        if (sf == 1) subagentType = Encoding.UTF8.GetString(sb).Trim();
                        else if (sf == 2) subagentRole = Encoding.UTF8.GetString(sb).Trim();
                        else if (sf == 3) subagentPrompt = Encoding.UTF8.GetString(sb).Trim();
                    }
                    break;
            }
        }

        return new TrajectoryMetadataInfo(
            parentId,
            rootId,
            string.IsNullOrWhiteSpace(workspaceUri) ? fallbackWorkspaceUri : workspaceUri,
            subagentType,
            subagentRole,
            subagentPrompt);
    }

    /// <summary>Extracts parent conversation ID (f6) and branch step index (f2) from parent_references.data.</summary>
    public static ParentReferenceInfo ExtractParentReference(ReadOnlySpan<byte> blob)
    {
        string parentConversationId = string.Empty;
        int branchStepIndex = 0;

        int pos = 0;
        while (TryReadField(blob, ref pos, out int field, out int wireType, out ulong varint, out ReadOnlySpan<byte> bytes))
        {
            if (field == 2 && wireType == 0 && varint <= int.MaxValue)
                branchStepIndex = (int)varint;
            else if (field == 6 && wireType == 2 && bytes.Length > 0)
                parentConversationId = Encoding.UTF8.GetString(bytes).Trim();
        }

        return new ParentReferenceInfo(parentConversationId, branchStepIndex);
    }

    /// <summary>Extracts model display name, slug, and context window limit from a gen_metadata.data blob.</summary>
    public static GenMetadataInfo ExtractGenMetadata(ReadOnlySpan<byte> data)
    {
        string? display = null;
        string? slug = null;
        long? contextLimit = null;

        int pos = 0;
        while (TryReadField(data, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || field != 1) continue;
            int innerPos = 0;
            while (TryReadField(bytes, ref innerPos, out int f, out int wt, out _, out ReadOnlySpan<byte> b))
            {
                if (wt != 2) continue;
                if (f == 21 && b.Length > 0)
                {
                    display = Encoding.UTF8.GetString(b).Trim();
                }
                else if (f == 19 && b.Length > 0)
                {
                    slug = Encoding.UTF8.GetString(b).Trim();
                }
                else if (f == 9)
                {
                    long? limit = ExtractContextLimitFromF9(b);
                    if (limit is > 0) contextLimit = limit;
                }
            }
        }

        return new GenMetadataInfo(display, slug, contextLimit);
    }

    /// <summary>Extracts clean content from "[Message] timestamp=... sender=... content=..." envelopes.</summary>
    public static string ExtractContentFromMessageEnvelope(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        const string marker = "content=";
        int idx = raw.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return raw.Trim();
        string body = raw[(idx + marker.Length)..];
        int endTag = body.IndexOf("</SYSTEM_MESSAGE>", StringComparison.Ordinal);
        if (endTag >= 0) body = body[..endTag];
        return body.Trim();
    }

    /// <summary>Parses a send_message tool call's arguments JSON into a clean <see cref="SendMessageCall"/>.</summary>
    public static bool TryParseSendMessageArguments(string? argumentsJson, out SendMessageCall call)
    {
        call = default;
        if (string.IsNullOrWhiteSpace(argumentsJson)) return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            string message = string.Empty;
            string recipient = string.Empty;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                if (prop.Name.Equals("Message", StringComparison.OrdinalIgnoreCase))
                    message = prop.Value.GetString()?.Trim() ?? string.Empty;
                else if (prop.Name.Equals("Recipient", StringComparison.OrdinalIgnoreCase))
                    recipient = prop.Value.GetString()?.Trim() ?? string.Empty;
            }
            if (message.Length == 0) return false;
            call = new SendMessageCall(recipient, message);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsImageMedia(string mime, string path)
    {
        if (mime.Length > 0)
            return mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

        string ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".avif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".heic", StringComparison.OrdinalIgnoreCase);
    }

    static bool TryExtractSendMessageToolCall(ReadOnlySpan<byte> toolCallBytes, out SendMessageCall call)
    {
        call = default;
        string? name = null;
        string? argsJson = null;

        int pos = 0;
        while (TryReadField(toolCallBytes, ref pos, out int f, out int wt, out _, out ReadOnlySpan<byte> b))
        {
            if (wt != 2 || b.Length == 0) continue;
            if (f == 2) name = Encoding.UTF8.GetString(b).Trim();
            else if (f == 3) argsJson = Encoding.UTF8.GetString(b);
        }

        if (!string.Equals(name, "send_message", StringComparison.OrdinalIgnoreCase))
            return false;

        return TryParseSendMessageArguments(argsJson, out call);
    }

    static string? ExtractFirstStringField(ReadOnlySpan<byte> bytes, int targetField)
    {
        int pos = 0;
        while (TryReadField(bytes, ref pos, out int f, out int wt, out _, out ReadOnlySpan<byte> b))
        {
            if (wt == 2 && f == targetField && b.Length > 0)
                return Encoding.UTF8.GetString(b);
        }
        return null;
    }

    static long? ExtractContextLimitFromF9(ReadOnlySpan<byte> f9)
    {
        int pos = 0;
        while (TryReadField(f9, ref pos, out int field, out int wireType, out _, out ReadOnlySpan<byte> bytes))
        {
            if (wireType != 2 || field != 10) continue;
            int innerPos = 0;
            while (TryReadField(bytes, ref innerPos, out int f, out int wt, out ulong v, out _))
            {
                if (wt == 0 && f == 4 && v > 0 && v <= 50_000_000)
                    return (long)v;
            }
        }
        return null;
    }

    static StepUsage ParseUsageBlock(ReadOnlySpan<byte> block)
    {
        long newIn = 0, outTotal = 0, cacheHit = 0, outResp = 0, outThink = 0;
        int pos = 0;
        while (TryReadField(block, ref pos, out int field, out int wireType, out ulong val, out _))
        {
            if (wireType != 0) continue;
            switch (field)
            {
                case 2: newIn = (long)val; break;
                case 3: outTotal = (long)val; break;
                case 5: cacheHit = (long)val; break;
                case 9: outResp = (long)val; break;
                case 10: outThink = (long)val; break;
            }
        }
        return new StepUsage(newIn, outTotal, cacheHit, outResp, outThink);
    }

    static DateTimeOffset? ParseTimestamp(ReadOnlySpan<byte> protoTimestamp)
    {
        long seconds = 0;
        long nanos = 0;
        int pos = 0;
        while (TryReadField(protoTimestamp, ref pos, out int field, out int wireType, out ulong val, out _))
        {
            if (wireType != 0) continue;
            if (field == 1) seconds = (long)val;
            else if (field == 2) nanos = (long)val;
        }

        if (seconds < 1_577_836_800L || seconds > 4_102_444_800L)
            return null;

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds)
                .AddTicks(Math.Clamp(nanos / 100, 0, TimeSpan.TicksPerSecond - 1))
                .ToLocalTime();
        }
        catch
        {
            return null;
        }
    }

    static bool TryReadField(
        ReadOnlySpan<byte> buffer,
        ref int pos,
        out int fieldNumber,
        out int wireType,
        out ulong varintValue,
        out ReadOnlySpan<byte> bytesValue)
    {
        fieldNumber = 0;
        wireType = 0;
        varintValue = 0;
        bytesValue = default;

        if (pos >= buffer.Length) return false;
        if (!TryReadVarint(buffer, ref pos, out ulong tag)) return false;

        fieldNumber = (int)(tag >> 3);
        wireType = (int)(tag & 7);
        if (fieldNumber <= 0) return false;

        switch (wireType)
        {
            case 0:
                return TryReadVarint(buffer, ref pos, out varintValue);

            case 1:
                if (pos + 8 > buffer.Length) return false;
                pos += 8;
                return true;

            case 2:
                if (!TryReadVarint(buffer, ref pos, out ulong len) || len > (ulong)(buffer.Length - pos))
                    return false;
                bytesValue = buffer.Slice(pos, (int)len);
                pos += (int)len;
                return true;

            case 5:
                if (pos + 4 > buffer.Length) return false;
                pos += 4;
                return true;

            default:
                return false;
        }
    }

    static bool TryReadVarint(ReadOnlySpan<byte> buffer, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < buffer.Length && shift < 64)
        {
            byte b = buffer[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }
}
