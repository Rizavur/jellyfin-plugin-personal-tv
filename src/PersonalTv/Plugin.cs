using System;
using System.Collections.Generic;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace PersonalTv;

/// <summary>Television from Xtream providers, with a login for each person.</summary>
/// <param name="paths">Where the server keeps its files.</param>
/// <param name="serializer">Reads and writes the settings.</param>
public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<PluginConfiguration>(paths, serializer), IHasWebPages
{
    /// <summary>What the plugin's folder is called.</summary>
    public const string Folder = "personal-tv";

    /// <summary>Gets what Jellyfin knows the plugin by. Never changes.</summary>
    public static Guid Key { get; } = new("7c0b7f0e-4a55-4f0a-9d55-3f1b1f6d2a41");

    /// <inheritdoc />
    public override string Name => "Personal TV";

    /// <inheritdoc />
    public override Guid Id => Key;

    /// <inheritdoc />
    public override string Description => "Live TV, films and shows from Xtream providers, with a login for each person.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages() =>
        [new PluginPageInfo { Name = Name, EmbeddedResourcePath = "PersonalTv.Pages.logins.html" }];
}

/// <summary>What an administrator can set for all. Everything about a login is somewhere else, see LoginStore.</summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets a value indicating whether people may enter a login of their own.</summary>
    public bool AllowsOwnLogins { get; set; } = true;
}
