using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SS14.Launcher.Models.SanabiDownload;

internal sealed partial class SanabiFileDownloader
{
    // Footprint: gives up parallel ranges, so this is slower. Vanilla sends a game server one GET without Range. Range may
    // only be used to continue a download that was interrupted, never in the first request for a file.
    private async Task DownloadInSingleRequestAsync(
        SafeFileHandle file,
        string path,
        IReadOnlyList<string> urls,
        string? sha256,
        Helpers.DownloadProgressCallback? progress,
        CancellationToken cancel)
    {
        var journalPath = GetJournalPath(path);
        var download = new SingleDownload(file, journalPath, sha256 != null, progress);
        if (LoadJournal(journalPath, file, sha256) is { } parts)
            download.Resume(parts);

        try
        {
            await session.RetryAsync($"downloading {urls[0]}", async attempt =>
            {
                // The connection can still fail after the last byte was received.
                if (download.IsComplete)
                    return;

                var rest = download.GetResumeRange();
                var ifRange = rest != null && sha256 == null ? download.ETag : null;
                using var response = await SendAsync(attempt, urls, rest, ifRange).ConfigureAwait(false);

                download.Begin(response, rest);
                await using var body = await attempt.OpenBodyAsync(response).ConfigureAwait(false);
                await download.CopyAsync(attempt, body).ConfigureAwait(false);
            }, cancel, alternatives: urls.Count).ConfigureAwait(false);
        }
        finally
        {
            download.Save();
        }
    }

    /// <summary>
    ///     A file downloaded from start to end, and how far it got.
    /// </summary>
    private sealed class SingleDownload(
        SafeFileHandle file,
        string journalPath,
        bool hasHash,
        Helpers.DownloadProgressCallback? progress)
    {
        private static readonly TimeSpan SaveInterval = ReportInterval * ReportsPerJournalSave;

        private long _position;
        private long _furthest;
        private long? _length;
        private long _lastReport;
        private long _lastSave;

        public EntityTagHeaderValue? ETag { get; private set; }

        public bool IsComplete => _length != null && _position >= _length;

        public void Resume(PartList parts)
        {
            // Older versions downloaded these in parts as well, only what's before the first gap is of use.
            var missing = parts.GetMissing();
            _position = missing.Length == 0 ? parts.Length : missing[0].Start;
            _furthest = _position;
            _length = parts.Length;
            ETag = parts.ETag;
        }

        /// <returns>Null if the whole file has to be requested.</returns>
        public RangeHeaderValue? GetResumeRange()
        {
            // Without a hash to check at the end, the server has to vouch that it's still the same file.
            var canResume = _position > 0 && _length != null && (hasHash || ETag != null);
            return canResume ? new RangeHeaderValue(_position, _length - 1) : null;
        }

        /// <summary>
        ///     Prepares for the body of <paramref name="response"/>, which is the whole file unless the server agreed to
        ///         send only <paramref name="requested"/>.
        /// </summary>
        public void Begin(HttpResponseMessage response, RangeHeaderValue? requested)
        {
            var range = response.Content.Headers.ContentRange;
            var isRest = requested != null && response.StatusCode == HttpStatusCode.PartialContent;
            if (requested != null
                && (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    || isRest && (range?.From != _position || range.Length != _length)))
            {
                _position = 0;
                throw new InvalidDataException("The file changed since the download was interrupted");
            }

            response.EnsureSuccessStatusCode();
            if (isRest)
                return;

            _position = 0;
            _length = response.Content.Headers.ContentLength;
            ETag = GetStrongETag(response);
            WriteToDisk(() => RandomAccess.SetLength(file, _length ?? 0));
            Save();
        }

        public async Task CopyAsync(SanabiDownloadAttempt attempt, Stream body)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int read;
                while ((read = await body.ReadAsync(buffer, attempt.Cancel).ConfigureAwait(false)) > 0)
                {
                    await WriteToDiskAsync(file, buffer.AsMemory(0, read), _position).ConfigureAwait(false);
                    _position += read;

                    // Re-downloading what we already had once doesn't count.
                    if (_position > _furthest)
                    {
                        _furthest = _position;
                        attempt.ReportProgress();
                    }

                    Report();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (_position < _length)
                throw new EndOfStreamException("Connection closed before everything was sent");

            _length = _position;
            progress?.Invoke(_position, _position);
        }

        /// <summary>
        ///     Remembers on disk how far the download got.
        /// </summary>
        public void Save()
        {
            if (_length is not > 0)
                return;

            _lastSave = Environment.TickCount64;
            SaveJournal(journalPath, new PartList(_length.Value, ETag, [new Range(_position, _length.Value)], connections: 1));
        }

        private void Report()
        {
            var now = Environment.TickCount64;
            if (_length != null && now - _lastReport >= ReportInterval.TotalMilliseconds)
            {
                _lastReport = now;
                progress?.Invoke(_position, _length.Value);
            }

            if (now - _lastSave >= SaveInterval.TotalMilliseconds)
                Save();
        }
    }
}
