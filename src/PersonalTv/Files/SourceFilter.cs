using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace PersonalTv.Files;

/// <summary>
/// Makes apps play films of a provider through the server, as they do with its own files.
/// </summary>
/// <remarks>
/// Jellyfin tells apps the link that is in the file. It leads from the server to itself, so an app somewhere else that
/// tries it finds nothing.
/// </remarks>
internal sealed class SourceFilter : IResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { Value: { } answer })
        {
            return;
        }

        var sources = answer switch
        {
            PlaybackInfoResponse info => info.MediaSources,
            BaseItemDto item => Of(item),
            QueryResult<BaseItemDto> list => list.Items.SelectMany(Of),
            IEnumerable<BaseItemDto> list => list.SelectMany(Of),
            _ => [],
        };
        foreach (var source in sources ?? [])
        {
            if (source.Path?.Contains(FileLinks.Way, StringComparison.Ordinal) != true)
            {
                continue;
            }

            source.Path = Path.GetFileName(new Uri(source.Path).AbsolutePath);
            source.Protocol = MediaProtocol.File;
            source.IsRemote = false;
            // That of the file with the link, which has a hundred bytes.
            source.Size = null;
        }

        static IEnumerable<MediaSourceInfo> Of(BaseItemDto item) => item.MediaSources ?? [];
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
