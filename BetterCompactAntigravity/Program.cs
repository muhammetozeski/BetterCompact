using System.Text;

namespace BetterCompactAntigravity;

/// <summary>
/// Exports Antigravity (Gemini) conversations (local, remote/cloudproxy, subagent, and /btw)
/// into standardized, optionally split Markdown files.
/// </summary>
static class Program
{
    const int ExitSuccess = 0;
    const int ExitFailure = 1;
    const string DatabaseExtension = ".db";
    const string JsonlExtension = ".jsonl";

    static int Main(string[] arguments)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        try
        {
            if (arguments.Length == 0)
            {
                CommonCommandLine.PrintHelp(
                    "BetterCompactAntigravity.exe",
                    "Antigravity / Gemini",
                    "Antigravity sohbet UUID'si, uzak kaynak yolu, .db veya transcript .jsonl yolu",
                    splitsByDefault: false);
                return ExitSuccess;
            }

            if (!CommonCommandLine.TryParse(arguments, defaultSplitOutput: false, out CommonOptions? options, out string error, out bool showHelp))
            {
                if (showHelp)
                {
                    CommonCommandLine.PrintHelp(
                        "BetterCompactAntigravity.exe",
                        "Antigravity / Gemini",
                        "Antigravity sohbet UUID'si, uzak kaynak yolu, .db veya transcript .jsonl yolu",
                        splitsByDefault: false);
                    return ExitSuccess;
                }
                ConsoleReport.Error(error);
                return ExitFailure;
            }

            OperationResult<bool> result = RunSafely(() => Execute(options!), operationName: "BetterCompactAntigravity");
            if (!result.Succeeded)
            {
                ConsoleReport.Error(result.Error?.Message ?? "Bilinmeyen hata.");
                return ExitFailure;
            }
            return ExitSuccess;
        }
        finally
        {
            Logger.Flush();
        }
    }

    static void Execute(CommonOptions options)
    {
        if (options.ListMode)
        {
            List<SessionSummaryItem> items = ConversationReader.ListSessions(options.ListLimit, options.FindQuery);
            ConsoleReport.PrintSessionList("Antigravity", items, options.FindQuery);
            return;
        }

        string input = Environment.ExpandEnvironmentVariables(options.Input).Trim('"').Trim();
        (string conversationId, string? explicitPath, string? explicitCascadeId) = ResolveInput(input);

        CompactDocument document = new ConversationReader(options).Read(conversationId, explicitPath, explicitCascadeId);
        ExportPipeline.WriteAndReport(document, options);
    }

    static (string ConversationId, string? ExplicitPath, string? ExplicitCascadeId) ResolveInput(string input)
    {
        if (input.EndsWith(DatabaseExtension, StringComparison.OrdinalIgnoreCase))
        {
            string fullPath = Path.GetFullPath(input);
            string stem = Path.GetFileNameWithoutExtension(fullPath);
            string id = Guid.TryParse(stem, out Guid parsed) ? parsed.ToString("D") : stem;
            return (id, fullPath, null);
        }

        if (input.EndsWith(JsonlExtension, StringComparison.OrdinalIgnoreCase))
        {
            string fullPath = Path.GetFullPath(input);
            string id = ExtractGuidFromPath(fullPath) ?? Path.GetFileNameWithoutExtension(fullPath);
            return (id, fullPath, null);
        }

        if (Guid.TryParse(input, out Guid directGuid))
        {
            string dashed = directGuid.ToString("D");
            // Preserve non-dashed remote subagent IDs (e.g. 32-hex) as primary cascadeId candidate.
            string? rawCandidate = !input.Equals(dashed, StringComparison.OrdinalIgnoreCase) ? input : null;
            return (dashed, null, rawCandidate);
        }

        // Support full remote resource paths like "v1/default/jetski_remote_agents_3p_devbox/<uuid>".
        int lastSlash = input.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash + 1 < input.Length)
        {
            string tail = input[(lastSlash + 1)..];
            if (Guid.TryParse(tail, out Guid tailGuid))
                return (tailGuid.ToString("D"), null, input);
        }

        throw new ArgumentException($"Geçerli bir Antigravity sohbet UUID'si, uzak kaynak yolu, .db veya .jsonl yolu değil: {input}");
    }

    static string? ExtractGuidFromPath(string fullPath)
    {
        string[] segments = fullPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            if (Guid.TryParse(segments[i], out Guid parsed))
                return parsed.ToString("D");
        }
        return null;
    }
}
