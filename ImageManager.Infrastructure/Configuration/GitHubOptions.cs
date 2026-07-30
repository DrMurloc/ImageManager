namespace ImageManager.Configuration;

public sealed class GitHubOptions
{
    public const string Section = "GitHub";

    public string Owner { get; set; } = "";

    public string Repo { get; set; } = "";

    public string Branch { get; set; } = "main";

    // Fine-grained personal access token with Contents: read and write on the chapter repository.
    public string Token { get; set; } = "";

    // Commit author. Use the address on the GitHub account so commits are attributed to it.
    public string AuthorName { get; set; } = "";

    public string AuthorEmail { get; set; } = "";
}
