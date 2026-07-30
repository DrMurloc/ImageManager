using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImageManager.Domain;

// Stable identity for a chapter, derived from its Google Drive file id, which survives both
// renames and renumbers in Drive.
//
// The repository is public, so the id is hashed rather than published: the manifest can still
// recognise a chapter across syncs without revealing anything about the Drive behind it.
public static class ChapterIdentity
{
    public static string For(string driveFileId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(driveFileId)))[..16].ToLowerInvariant();
}

public sealed record ManifestChapter(
    string Id,
    string Book,
    int Number,
    string Title,
    string MarkdownPath,
    string DocxPath,
    string MarkdownSha);

// The state of every chapter as last committed, stored as a single file at the repository root.
//
// One read gives the sync everything it needs: which chapter each file belongs to, what number it
// used to carry (so stale search chunks can be dropped), and the blob hash that says whether the
// prose actually changed. Keeping it here rather than in front matter leaves the markdown files as
// pure prose, which is the whole point of committing them.
public sealed record ChapterManifest(IReadOnlyList<ManifestChapter> Chapters)
{
    public static readonly ChapterManifest Empty = new(Array.Empty<ManifestChapter>());

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static ChapterManifest Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;

        try
        {
            var parsed = JsonSerializer.Deserialize<ChapterManifest>(json, Options);

            // A manifest of "{}" deserializes with no chapter list at all, which would fault the
            // moment anything enumerated it.
            return parsed?.Chapters is null ? Empty : parsed;
        }
        catch (JsonException)
        {
            // A manifest we cannot read would otherwise strand every chapter; treating it as
            // empty re-proposes them instead, which the approval step can sort out.
            return Empty;
        }
    }

    // Sorted so the committed file only changes when a chapter does, never because Drive happened
    // to enumerate folders in a different order.
    public string ToJson()
    {
        var ordered = Chapters
            .OrderBy(c => c.Book, StringComparer.Ordinal)
            .ThenBy(c => c.Number)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .ToList();

        return JsonSerializer.Serialize(new ChapterManifest(ordered), Options) + "\n";
    }

    public ManifestChapter? Find(string id) => Chapters.FirstOrDefault(c => c.Id == id);
}
