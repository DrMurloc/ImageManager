using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImageManager.Application;
using ImageManager.Configuration;
using Microsoft.Extensions.Options;

namespace ImageManager.Infrastructure;

// Commits to GitHub through the Git Data API: upload blobs, build a tree, create a commit, move the
// branch ref. No clone and no working copy, which matters because the app's local disk is ephemeral
// and a repository sitting on it would not survive a restart.
public sealed class GitHubApiPublisher : IGitPublisher
{
    private const string ApiRoot = "https://api.github.com";
    private const string BlobMode = "100644";

    private readonly IHttpClientFactory _factory;
    private readonly GitHubOptions _options;

    public GitHubApiPublisher(IHttpClientFactory factory, IOptions<GitHubOptions> options)
    {
        _factory = factory;
        _options = options.Value;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_options.Owner) &&
        !string.IsNullOrWhiteSpace(_options.Repo) &&
        !string.IsNullOrWhiteSpace(_options.Token);

    public string RepositoryUrl => $"https://github.com/{_options.Owner}/{_options.Repo}";

    private string Repo => $"{ApiRoot}/repos/{_options.Owner}/{_options.Repo}";

    public async Task<string?> ReadTextAsync(string path, CancellationToken ct = default)
    {
        EnsureConfigured();

        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Repo}/contents/{EscapePath(path)}?ref={_options.Branch}");

        // The raw media type returns file content directly instead of base64 inside a JSON envelope.
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("application/vnd.github.raw");

        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;

        await ThrowIfFailed(response, $"read {path}", ct);
        return await response.Content.ReadAsStringAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> ListAsync(CancellationToken ct = default)
    {
        EnsureConfigured();

        using var client = Client();
        var head = await HeadAsync(client, ct);
        if (head is null) return new Dictionary<string, string>(StringComparer.Ordinal);

        return await TreeAsync(client, head.TreeSha, ct);
    }

    public async Task<string?> CommitAsync(RepoCommit commit, string? parentCommitSha = null, CancellationToken ct = default)
    {
        EnsureConfigured();
        using var client = Client();

        // A caller that already knows the parent skips the ref read entirely, which is the only part
        // of this sequence that can come back stale.
        var head = parentCommitSha is null
            ? await HeadAsync(client, ct)
            : await CommitHeadAsync(client, parentCommitSha, ct);

        var entries = new List<TreeEntry>();
        foreach (var file in commit.Files)
            entries.Add(new TreeEntry(file.Path, BlobMode, "blob", await CreateBlobAsync(client, file.Content, ct)));

        var moves = commit.Moves ?? Array.Empty<RepoMove>();

        // A deletion is a tree entry with a null sha, which only means anything relative to a base
        // tree. Paths that are not in that tree would fail the whole commit, so they are filtered:
        // a file someone already removed by hand should not block a sync.
        if (head is not null && (commit.Deletions.Count > 0 || moves.Count > 0))
        {
            var present = await TreeAsync(client, head.TreeSha, ct);

            foreach (var path in commit.Deletions.Where(present.ContainsKey))
                entries.Add(new TreeEntry(path, BlobMode, "blob", null));

            // The destination points at the source's existing blob, so the content cannot differ by
            // a single byte -- which is what lets git match the rename with certainty.
            foreach (var move in moves)
            {
                if (!present.TryGetValue(move.From, out var blob)) continue;
                entries.Add(new TreeEntry(move.To, BlobMode, "blob", blob));
                entries.Add(new TreeEntry(move.From, BlobMode, "blob", null));
            }
        }

        if (entries.Count == 0) return null;

        var treeSha = await CreateTreeAsync(client, head?.TreeSha, entries, ct);

        // Identical tree means the sync had nothing to say after all; an empty commit would just be
        // noise in the history.
        if (head is not null && treeSha == head.TreeSha) return null;

        var commitSha = await CreateCommitAsync(client, commit.Message, treeSha, head?.CommitSha, ct);
        await MoveBranchAsync(client, commitSha, head is not null, ct);
        return commitSha;
    }

    private sealed record Head(string CommitSha, string TreeSha);

    // Null when the branch has no commits yet, which is the state of a freshly created repository.
    private async Task<Head?> HeadAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync($"{Repo}/git/ref/heads/{_options.Branch}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await ThrowIfFailed(response, "read branch head", ct);

        using var reference = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var commitSha = reference.RootElement.GetProperty("object").GetProperty("sha").GetString()!;

        using var commit = await GetJsonAsync(client, $"{Repo}/git/commits/{commitSha}", "read head commit", ct);
        return new Head(commitSha, commit.RootElement.GetProperty("tree").GetProperty("sha").GetString()!);
    }

    // Commit objects are immutable, so reading one is always consistent.
    private async Task<Head> CommitHeadAsync(HttpClient client, string commitSha, CancellationToken ct)
    {
        using var commit = await GetJsonAsync(client, $"{Repo}/git/commits/{commitSha}", "read commit", ct);
        return new Head(commitSha, commit.RootElement.GetProperty("tree").GetProperty("sha").GetString()!);
    }

    private async Task<Dictionary<string, string>> TreeAsync(HttpClient client, string treeSha, CancellationToken ct)
    {
        using var tree = await GetJsonAsync(client, $"{Repo}/git/trees/{treeSha}?recursive=1", "read tree", ct);

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in tree.RootElement.GetProperty("tree").EnumerateArray())
        {
            if (entry.GetProperty("type").GetString() == "blob")
                files[entry.GetProperty("path").GetString()!] = entry.GetProperty("sha").GetString()!;
        }

        return files;
    }

    private async Task<string> CreateBlobAsync(HttpClient client, byte[] content, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["content"] = Convert.ToBase64String(content),
            ["encoding"] = "base64"
        };

        using var blob = await PostJsonAsync(client, HttpMethod.Post, $"{Repo}/git/blobs", payload, "create blob", ct);
        return blob.RootElement.GetProperty("sha").GetString()!;
    }

    private async Task<string> CreateTreeAsync(HttpClient client, string? baseTree, List<TreeEntry> entries, CancellationToken ct)
    {
        var payload = new Dictionary<string, object> { ["tree"] = entries };
        if (baseTree is not null) payload["base_tree"] = baseTree;

        using var tree = await PostJsonAsync(client, HttpMethod.Post, $"{Repo}/git/trees", payload, "create tree", ct);
        return tree.RootElement.GetProperty("sha").GetString()!;
    }

    private async Task<string> CreateCommitAsync(HttpClient client, string message, string treeSha, string? parent, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["message"] = message,
            ["tree"] = treeSha
        };

        if (parent is not null) payload["parents"] = new[] { parent };

        // Without an author GitHub attributes the commit to whoever owns the token, which is the
        // right fallback but shows up as the account rather than the person.
        if (!string.IsNullOrWhiteSpace(_options.AuthorEmail))
            payload["author"] = new Dictionary<string, string>
            {
                ["name"] = string.IsNullOrWhiteSpace(_options.AuthorName) ? _options.Owner : _options.AuthorName,
                ["email"] = _options.AuthorEmail
            };

        using var commit = await PostJsonAsync(client, HttpMethod.Post, $"{Repo}/git/commits", payload, "create commit", ct);
        return commit.RootElement.GetProperty("sha").GetString()!;
    }

    private async Task MoveBranchAsync(HttpClient client, string commitSha, bool branchExists, CancellationToken ct)
    {
        if (branchExists)
        {
            var payload = new Dictionary<string, object> { ["sha"] = commitSha };
            using var _ = await PostJsonAsync(client, HttpMethod.Patch, $"{Repo}/git/refs/heads/{_options.Branch}", payload, "move branch", ct);
            return;
        }

        var create = new Dictionary<string, object>
        {
            ["ref"] = $"refs/heads/{_options.Branch}",
            ["sha"] = commitSha
        };

        using var __ = await PostJsonAsync(client, HttpMethod.Post, $"{Repo}/git/refs", create, "create branch", ct);
    }

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.Token);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ImageManager-ChapterSync");
        return client;
    }

    private async Task<JsonDocument> GetJsonAsync(HttpClient client, string url, string what, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, ct);
        await ThrowIfFailed(response, what, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<JsonDocument> PostJsonAsync(
        HttpClient client, HttpMethod method, string url, object payload, string what, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(payload) };
        using var response = await client.SendAsync(request, ct);
        await ThrowIfFailed(response, what, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    // GitHub's error bodies say exactly what it objected to, and this runs while the user watches,
    // so the message is worth surfacing instead of a bare status code.
    private static async Task ThrowIfFailed(HttpResponseMessage response, string what, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        var body = await response.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException($"GitHub failed to {what}: {(int)response.StatusCode} {response.ReasonPhrase}. {body}");
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
            throw new InvalidOperationException(
                "GitHub:Owner / Repo / Token are not configured. Add them via User Secrets.");
    }

    // Path separators have to survive; spaces and the rest do not.
    private static string EscapePath(string path)
        => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private sealed record TreeEntry(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("mode")] string Mode,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("sha")] string? Sha);
}
