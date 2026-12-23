using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Linq;

namespace Soenneker.UsaSpending.Runners.OpenApiClient.Utils;

internal sealed class ReferenceSource(ILogger<ReferenceSource> logger, IConfiguration configuration)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        DefaultRequestHeaders =
        {
            { "Accept", "application/json, text/plain, */*" }
        },
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 32 * 1024 * 1024
    };

    internal async Task<JsonObject> Load(CancellationToken token)
    {
        const string repo = "fedspendingtransparency/usaspending-api";
        const string prefix = "usaspending_api/api_contracts/contracts/v2/";
        var catalog = new BlueprintCatalog();
        if (configuration["UsaSpending:ContractsDirectory"] is string local && !string.IsNullOrWhiteSpace(configuration["UsaSpending:LocalDirectory"]))
        {
            catalog.AddReference("search_filters.md", await File.ReadAllTextAsync(Path.Combine(local, "../../search_filters.md"), token));
            foreach (string file in Directory.EnumerateFiles(local, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                catalog.Add(Path.GetRelativePath(local, file).Replace(Path.DirectorySeparatorChar, '/'), await File.ReadAllTextAsync(file, token));
            return catalog.Build();
        }

        var head = JsonNode.Parse(await Get(new Uri($"https://api.github.com/repos/{repo}/commits/HEAD"), token));
        string sha = head?["sha"]?.GetValue<string>() ?? throw new InvalidDataException("Missing revision.");
        if (sha.Length != 40 || !sha.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid revision.");
        var listing = JsonNode.Parse(await Get(new Uri($"https://api.github.com/repos/{repo}/git/trees/{sha}?recursive=1"), token));
        if (listing?["truncated"]?.GetValue<bool>() != false || listing["tree"] is not JsonArray entries)
            throw new InvalidDataException("Incomplete USAspending contract listing.");

        var files = entries.Select(e => e!["path"]!.GetValue<string>()).Where(p => p.StartsWith(prefix, StringComparison.Ordinal)
            && p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray();
        logger.LogInformation("Loading {Count} contracts from {Revision}", files.Length, sha);
        catalog.AddReference("search_filters.md", await Get(new Uri($"https://raw.githubusercontent.com/{repo}/{sha}/usaspending_api/api_contracts/search_filters.md"), token));
        foreach (string[] batch in files.Chunk(4))
        {
            var documents = await Task.WhenAll(batch.Select(file => Get(new Uri($"https://raw.githubusercontent.com/{repo}/{sha}/{file}"), token)));
            for (int i = 0; i < batch.Length; i++)
                catalog.Add(batch[i][prefix.Length..], documents[i]);
        }
        return catalog.Build();
    }

    private async Task<string> Get(Uri uri, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt) + Random.Shared.NextDouble());
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (uri.Host == "api.github.com")
                    request.Headers.UserAgent.ParseAdd("Soenneker.UsaSpending/1.0");
                using HttpResponseMessage response = await Client.SendAsync(request, token);
                if (response.Headers.RetryAfter is { } retry)
                    delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow ?? delay;
                response.EnsureSuccessStatusCode();
                string text = await response.Content.ReadAsStringAsync(token);
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException($"Incomplete documentation at {uri}.");
                return text;
            }
            catch (Exception e) when (attempt < 4 && !token.IsCancellationRequested && e is
                (HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                or TaskCanceledException or InvalidDataException))
            {
                if (delay > TimeSpan.FromMinutes(2))
                    throw;
                logger.LogWarning(e, "Retrying {Page} after attempt {Attempt}", uri, attempt);
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), token);
            }
        }
    }
}










