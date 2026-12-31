using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace BetterCompactAntigravity;

/// <summary>
/// Connects to the running Antigravity Language Server over Connect HTTP+JSON
/// (using either inherited environment variables or live daemon discovery files)
/// to fetch remote/cloudproxy or in-memory conversations.
/// </summary>
sealed class LanguageServerClient
{
    const bool IsLogEnabled = true;
    const string LanguageServerService = "exa.language_server_pb.LanguageServerService";
    const string ConversationService = "product.v1.ConversationService";

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    internal readonly record struct EndpointCandidate(string Address, string CsrfToken, string Origin);

    internal sealed record RpcConversationPayload(
        string EndpointAddress,
        string EffectiveCascadeId,
        string StepsRawJson,
        string? GeneratorMetadataRawJson,
        string? ConversationMetaRawJson);

    /// <summary>
    /// Attempts to fetch trajectory steps and generator metadata for <paramref name="cascadeId"/>
    /// from the live Antigravity Language Server. Returns null when unavailable or not found.
    /// </summary>
    public static RpcConversationPayload? TryFetchConversation(string antigravityFolder, string conversationId, string? explicitCascadeId = null)
    {
        List<EndpointCandidate> candidates = DiscoverEndpoints(antigravityFolder);
        if (candidates.Count == 0)
        {
            Log("No live Antigravity Language Server endpoints discovered.", isRun: IsLogEnabled);
            return null;
        }

        List<string> cascadeCandidates = [];
        if (!string.IsNullOrWhiteSpace(explicitCascadeId))
            cascadeCandidates.Add(explicitCascadeId);
        if (!cascadeCandidates.Contains(conversationId, StringComparer.OrdinalIgnoreCase))
            cascadeCandidates.Add(conversationId);
        if (Guid.TryParse(conversationId, out Guid parsedGuid))
        {
            string noDash = parsedGuid.ToString("N");
            if (!cascadeCandidates.Contains(noDash, StringComparer.OrdinalIgnoreCase))
                cascadeCandidates.Add(noDash);
        }

        foreach (EndpointCandidate endpoint in candidates)
        {
            foreach (string cascadeId in cascadeCandidates)
            {
                string body = JsonSerializer.Serialize(new { cascadeId });
                RpcCallStatus status = TryPostJson(endpoint, LanguageServerService, "GetCascadeTrajectorySteps", body, out string stepsJson);
                if (status == RpcCallStatus.NetworkError)
                    break;
                if (status != RpcCallStatus.Ok || !HasStepsProperty(stepsJson))
                    continue;

                Log($"Fetched trajectory steps via RPC ({endpoint.Origin} @ {endpoint.Address}) for {cascadeId}; bytes={stepsJson.Length}", isRun: IsLogEnabled);

                TryPostJson(endpoint, LanguageServerService, "GetCascadeTrajectoryGeneratorMetadata", body, out string genMetaJson);

                string convBody = JsonSerializer.Serialize(new { conversationId });
                TryPostJson(endpoint, ConversationService, "GetConversation", convBody, out string convMetaJson);

                return new RpcConversationPayload(
                    endpoint.Address,
                    cascadeId,
                    stepsJson,
                    genMetaJson,
                    convMetaJson);
            }
        }

        return null;
    }

    static List<EndpointCandidate> DiscoverEndpoints(string antigravityFolder)
    {
        List<EndpointCandidate> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        string? envAddress = Environment.GetEnvironmentVariable("ANTIGRAVITY_LS_ADDRESS")?.Trim();
        string? envToken = Environment.GetEnvironmentVariable("ANTIGRAVITY_CSRF_TOKEN")?.Trim();
        if (!string.IsNullOrWhiteSpace(envAddress) && !string.IsNullOrWhiteSpace(envToken))
        {
            string normalizedEnv = NormalizeAddress(envAddress);
            if (seen.Add(normalizedEnv))
                result.Add(new EndpointCandidate(normalizedEnv, envToken, "env"));
        }

        string daemonDir = Path.Combine(antigravityFolder, "daemon");
        if (!Directory.Exists(daemonDir))
            return result;

        IEnumerable<FileInfo> files;
        try
        {
            files = new DirectoryInfo(daemonDir)
                .EnumerateFiles("*.json")
                .OrderByDescending(f => f.LastWriteTimeUtc);
        }
        catch
        {
            return result;
        }

        foreach (FileInfo file in files)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file.FullName, Encoding.UTF8));
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                int pid = root.TryGetProperty("pid", out JsonElement pidEl) && pidEl.TryGetInt32(out int p) ? p : 0;
                int httpPort = root.TryGetProperty("httpPort", out JsonElement portEl) && portEl.TryGetInt32(out int hp) ? hp : 0;
                string token = root.TryGetProperty("csrfToken", out JsonElement tokEl) && tokEl.ValueKind == JsonValueKind.String
                    ? (tokEl.GetString()?.Trim() ?? string.Empty)
                    : string.Empty;

                if (httpPort <= 0 || token.Length == 0) continue;
                if (pid > 0 && !IsLanguageServerProcessAlive(pid)) continue;

                string address = $"127.0.0.1:{httpPort}";
                if (seen.Add(address))
                    result.Add(new EndpointCandidate(address, token, file.Name));
            }
            catch
            {
                // Skip unreadable or malformed daemon metadata files.
            }
        }

        return result;
    }

    static string NormalizeAddress(string address) =>
        address.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase)
            ? "127.0.0.1:" + address["localhost:".Length..]
            : address;

    enum RpcCallStatus { Ok, HttpError, NetworkError }

    static bool IsLanguageServerProcessAlive(int pid)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            string name = proc.ProcessName;
            return name.Contains("language_server", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("antigravity", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    static RpcCallStatus TryPostJson(EndpointCandidate endpoint, string service, string method, string jsonBody, out string responseText)
    {
        responseText = string.Empty;
        try
        {
            string url = $"http://{endpoint.Address}/{service}/{method}";
            using HttpRequestMessage request = new(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Connect-Protocol-Version", "1");
            request.Headers.Add("x-antigravity-csrf-token", endpoint.CsrfToken);

            using HttpResponseMessage response = Http.Send(request);
            if (!response.IsSuccessStatusCode)
                return RpcCallStatus.HttpError;

            using Stream stream = response.Content.ReadAsStream();
            using StreamReader reader = new(stream, Encoding.UTF8);
            responseText = reader.ReadToEnd();
            return responseText.Length > 0 ? RpcCallStatus.Ok : RpcCallStatus.HttpError;
        }
        catch (Exception ex)
        {
            Log($"RPC {service}/{method} failed on {endpoint.Address}: {ex.Message}", isRun: IsLogEnabled);
            return RpcCallStatus.NetworkError;
        }
    }

    static bool HasStepsProperty(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("steps", out JsonElement steps) &&
                   steps.ValueKind == JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
    }

    internal static long ReadJsonInt64(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out JsonElement el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long n)) return n;
        if (el.ValueKind == JsonValueKind.String &&
            long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long s))
            return s;
        return 0;
    }

    internal static string ReadJsonString(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? string.Empty)
            : string.Empty;
}
