using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PersonalTv.Files;

/// <summary>
/// Makes the links that films and episodes are played with. They lead to this server and not to the provider, so nobody
/// learns the password from them, and each has a seal, so nobody can make one up.
/// </summary>
public sealed class FileLinks
{
    /// <summary>What every link has in it, and nothing else.</summary>
    public const string Way = "/PersonalTv/Files/";

    private readonly Lazy<byte[]> _secret;

    /// <summary>Initializes a new instance of the <see cref="FileLinks"/> class.</summary>
    /// <param name="folder">Where the secret is kept, because the links have to work after a restart too.</param>
    public FileLinks(string folder) => _secret = new Lazy<byte[]>(() => ReadOrMake(folder));

    /// <summary>Makes a link.</summary>
    /// <param name="server">How this server is reached from itself.</param>
    /// <param name="login">The id of the login.</param>
    /// <param name="kind">The provider's word for what it is, such as "movie".</param>
    /// <param name="file">What the provider calls it, such as "123.mkv".</param>
    /// <returns>The address.</returns>
    public string To(string server, Guid login, string kind, string file) =>
        $"{server}{Way}{login.ToString("N", CultureInfo.InvariantCulture)}/{kind}/{file}?seal={Seal(login, kind, file)}";

    /// <summary>Whether a link was made here.</summary>
    /// <param name="login">The id of the login.</param>
    /// <param name="kind">What it is.</param>
    /// <param name="file">What it is called.</param>
    /// <param name="seal">What the link says.</param>
    /// <returns>True if it was.</returns>
    public bool IsReal(Guid login, string kind, string file, string? seal) =>
        seal is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Seal(login, kind, file)), Encoding.UTF8.GetBytes(seal));

    private static byte[] ReadOrMake(string folder)
    {
        var path = Path.Combine(folder, "links.key");
        if (File.Exists(path) && File.ReadAllBytes(path) is { Length: 32 } known)
        {
            return known;
        }

        var secret = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(folder);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var file = new FileStream(path, options);
        file.Write(secret);
        return secret;
    }

    private string Seal(Guid login, string kind, string file) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_secret.Value, Encoding.UTF8.GetBytes($"{login:N}/{kind}/{file}")).AsSpan(0, 16));
}
