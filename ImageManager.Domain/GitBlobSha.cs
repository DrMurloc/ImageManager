using System.Security.Cryptography;
using System.Text;

namespace ImageManager.Domain;

// Git names a blob by the SHA-1 of "blob <length>\0" followed by the content. Computing that
// locally lets a sync compare a freshly-rendered chapter against the one already committed
// without uploading anything or keeping a side-channel of hashes.
public static class GitBlobSha
{
    public static string Of(byte[] content)
    {
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        var buffer = new byte[header.Length + content.Length];
        header.CopyTo(buffer, 0);
        content.CopyTo(buffer, header.Length);

        return Convert.ToHexString(SHA1.HashData(buffer)).ToLowerInvariant();
    }

    public static string Of(string text) => Of(Encoding.UTF8.GetBytes(text));
}
