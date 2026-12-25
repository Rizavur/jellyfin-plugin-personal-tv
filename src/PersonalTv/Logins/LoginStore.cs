using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace PersonalTv.Logins;

/// <summary>
/// Keeps the logins in a file of their own.
/// </summary>
/// <remarks>
/// Not in the plugin's settings, because Jellyfin hands those to every administrator's app, passwords included.
/// </remarks>
public sealed class LoginStore
{
    private static readonly JsonSerializerOptions _format = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly object _turn = new();
    private volatile Content _content;

    /// <summary>Initializes a new instance of the <see cref="LoginStore"/> class.</summary>
    /// <param name="folder">Where the file is. Made if it is not there.</param>
    public LoginStore(string folder)
    {
        _path = Path.Combine(folder, "logins.json");
        _content = Read(_path);
    }

    /// <summary>Gets all logins, in the order in which they were added. Never changes once it was returned.</summary>
    public IReadOnlyList<TvLogin> All => _content.Logins;

    /// <summary>
    /// Gets the removed logins whose channels may still be there. Jellyfin takes them away with its next update, and
    /// until then nobody may see them.
    /// </summary>
    public IReadOnlyList<Guid> Gone => _content.Gone;

    /// <summary>Finds one login.</summary>
    /// <param name="id">Its id.</param>
    /// <returns>The login, or null.</returns>
    public TvLogin? Find(Guid id) => All.FirstOrDefault(login => login.Id == id);

    /// <summary>Adds a login, or replaces the one with the same id.</summary>
    /// <param name="login">The login.</param>
    public void Save(TvLogin login)
    {
        ArgumentNullException.ThrowIfNull(login);
        lock (_turn)
        {
            var isKnown = Find(login.Id) is not null;
            Write(new([.. isKnown ? All.Select(other => other.Id == login.Id ? login : other) : All.Append(login)], Gone));
        }
    }

    /// <summary>Removes a login.</summary>
    /// <param name="id">Its id.</param>
    /// <returns>False if there was none.</returns>
    public bool Remove(Guid id)
    {
        lock (_turn)
        {
            if (Find(id) is null)
            {
                return false;
            }

            Write(new([.. All.Where(login => login.Id != id)], [.. Gone, id]));
            return true;
        }
    }

    /// <summary>Forgets removed logins that have no channels any more.</summary>
    /// <param name="stillThere">Those that have some.</param>
    public void ForgetGone(IReadOnlySet<Guid> stillThere)
    {
        lock (_turn)
        {
            Write(new(All, [.. Gone.Where(stillThere.Contains)]));
        }
    }

    private static Content Read(string path)
    {
        // A file that cannot be read has to stop the plugin. Starting empty would overwrite it at the next change.
        return File.Exists(path) ? JsonSerializer.Deserialize<Content>(File.ReadAllBytes(path), _format) ?? new([], []) : new([], []);
    }

    private void Write(Content content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Written beside the old one first, so that a power cut cannot leave half a file.
        var draft = _path + ".new";
        using (var file = new FileStream(draft, OnlyForTheServer()))
        {
            JsonSerializer.Serialize(file, content, _format);
        }

        File.Move(draft, _path, overwrite: true);
        _content = content;
    }

    private static FileStreamOptions OnlyForTheServer()
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    private sealed record Content(IReadOnlyList<TvLogin> Logins, IReadOnlyList<Guid> Gone);
}
