using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;
using PersonalTv.Logins;
using PersonalTv.Xtream;

namespace PersonalTv.Tuner;

/// <summary>
/// A channel that is being watched. However many people watch it, the provider sees one connection, and nobody but this
/// server learns the address with the password in it.
/// </summary>
internal sealed partial class ChannelStream : ILiveStream, IDirectStreamProvider
{
    /// <summary>A provider that hangs up is called again this often before the channel ends.</summary>
    private static readonly TimeSpan[] _pauses =
        [TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];

    /// <summary>How long a channel may take until the first picture arrives.</summary>
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(25);

    /// <summary>A connection on which nothing comes for this long is dead.</summary>
    private static readonly TimeSpan _silence = TimeSpan.FromSeconds(15);

    private readonly XtreamClient _client;
    private readonly TvLogin _login;
    private readonly int _stream;
    private readonly IDisposable _line;
    private readonly ILogger _logger;
    private readonly LiveBuffer _buffer = new();
    private readonly CancellationTokenSource _closing = new();
    private Task _pump = Task.CompletedTask;

    /// <summary>Initializes a new instance of the <see cref="ChannelStream"/> class.</summary>
    /// <param name="client">Opens the channel.</param>
    /// <param name="login">With whose login.</param>
    /// <param name="stream">The provider's id of the channel.</param>
    /// <param name="line">The connection it may use. Given back when the channel is closed.</param>
    /// <param name="source">What Jellyfin's player is told. Its path is set here.</param>
    /// <param name="server">How this server is reached from itself.</param>
    /// <param name="logger">Where to write what happens.</param>
    public ChannelStream(XtreamClient client, TvLogin login, int stream, IDisposable line, MediaSourceInfo source, string server, ILogger logger)
    {
        _client = client;
        _login = login;
        _stream = stream;
        _line = line;
        _logger = logger;
        MediaSource = source;
        TunerHostId = login.Id.ToString("N", CultureInfo.InvariantCulture);
        source.Path = $"{server}/LiveTv/LiveStreamFiles/{UniqueId}/stream.ts";
    }

    /// <inheritdoc />
    public int ConsumerCount { get; set; } = 1;

    /// <inheritdoc />
    public string OriginalStreamId { get; set; } = string.Empty;

    /// <inheritdoc />
    public string TunerHostId { get; }

    /// <inheritdoc />
    public bool EnableStreamSharing { get; private set; } = true;

    /// <inheritdoc />
    public MediaSourceInfo MediaSource { get; set; }

    /// <inheritdoc />
    public string UniqueId { get; } = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public async Task Open(CancellationToken openCancellationToken)
    {
        var firstPicture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pump = Task.Run(() => Pump(firstPicture), CancellationToken.None);
        try
        {
            await firstPicture.Task.WaitAsync(_patience, openCancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await Close().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task Close()
    {
        EnableStreamSharing = false;
        await _closing.CancelAsync().ConfigureAwait(false);
        // Until this is over, the provider still counts the connection.
        await _pump.ConfigureAwait(false);
    }

    /// <inheritdoc cref="ILiveStream.GetStream" />
    public Stream GetStream() => _buffer.NewReader();

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_closing.IsCancellationRequested)
        {
            _closing.Cancel();
        }

        // Not disposed, because the connection may still be closing and looks at it.
    }

    /// <summary>Carries everything from the provider into the buffer, until the channel is closed.</summary>
    private async Task Pump(TaskCompletionSource firstPicture)
    {
        var closing = _closing.Token;
        var failures = 0;
        try
        {
            while (true)
            {
                Exception problem;
                var before = _buffer.Written;
                try
                {
                    await Carry(firstPicture, closing).ConfigureAwait(false);
                    problem = new EndOfStreamException();
                }
                catch (Exception caught) when (caught is IOException or XtreamException && !closing.IsCancellationRequested)
                {
                    problem = caught;
                }

                // Before the first picture, somebody is waiting and should hear about it at once.
                if (!firstPicture.Task.IsCompleted)
                {
                    firstPicture.TrySetException(problem);
                    return;
                }

                // Something came, so this is a new problem and not the old one.
                failures = _buffer.Written - before > LiveBuffer.Packet * 1000 ? 0 : failures;
                if (failures == _pauses.Length)
                {
                    LogGivenUp(_login, _stream);
                    return;
                }

                LogInterrupted(_login, _stream);
                await Task.Delay(_pauses[failures++], closing).ConfigureAwait(false);
            }
        }
        catch (Exception) when (closing.IsCancellationRequested)
        {
            // A connection that is cut off while it is read complains in many ways.
            firstPicture.TrySetCanceled(CancellationToken.None);
        }
        finally
        {
            EnableStreamSharing = false;
            _buffer.End();
            _line.Dispose();
        }
    }

    private async Task Carry(TaskCompletionSource firstPicture, CancellationToken closing)
    {
        var channel = await _client.OpenChannel(_login, _stream, closing).ConfigureAwait(false);
        await using (channel.ConfigureAwait(false))
        {
            var bytes = new byte[64 * 1024];
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(closing);
            while (true)
            {
                silence.CancelAfter(_silence);
                int count;
                try
                {
                    count = await channel.ReadAsync(bytes, silence.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException problem) when (!closing.IsCancellationRequested)
                {
                    throw new IOException("Nothing came any more", problem);
                }

                if (count == 0)
                {
                    return;
                }

                _buffer.Write(bytes.AsSpan(0, count));
                firstPicture.TrySetResult();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Login}: channel {Stream} was interrupted, connecting again")]
    private partial void LogInterrupted(TvLogin login, int stream);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: channel {Stream} does not come back")]
    private partial void LogGivenUp(TvLogin login, int stream);
}
