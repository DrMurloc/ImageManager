namespace ImageManager.Configuration;

public sealed class GoogleDriveOptions
{
    public const string Section = "GoogleDrive";

    // Path to the service-account JSON key file, kept outside the repo. Preferred over inline.
    public string? ServiceAccountKeyPath { get; set; }

    // Inline service-account JSON, as an alternative to ServiceAccountKeyPath.
    public string? ServiceAccountJson { get; set; }

    // Drive folder ID of the /Commissions root, taken from the folder's URL.
    public string CommissionsRootFolderId { get; set; } = "";

    // Drive folder ID of the /Books root, under which per-book chapter folders are created.
    public string BooksRootFolderId { get; set; } = "";

    // Drive folder ID holding archived drafts, one folder per snapshot, each with a folder per book.
    // Used once to seed the chapter-version repository with the history the manuscript grew out of.
    public string SeedRootFolderId { get; set; } = "";
}
