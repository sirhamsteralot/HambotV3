using System.Text;

namespace HambotV2.Commands
{
    /// <summary>
    /// The one seam for downloading URL content (attachment CDN links, user-supplied image
    /// URLs): text or bytes over a single shared HttpClient, each response capped at a
    /// caller-supplied byte limit so a huge response fails the download instead of exhausting
    /// memory. Content validation is a caller-side post-step where the kind needs it (image
    /// sniff + size/type limits for profile images, none for the quote import). Abstracted so
    /// the commands stay unit-testable with a fake instead of a live HTTP call.
    /// </summary>
    internal interface IHttpContentDownloader
    {
        Task<string> DownloadTextAsync(string url, long maxBytes, CancellationToken cancellationToken = default);

        Task<byte[]> DownloadBytesAsync(string url, long maxBytes, CancellationToken cancellationToken = default);

        /// <summary>
        /// Downloads text like <see cref="DownloadTextAsync"/>, but validates the initial target
        /// and every redirect hop with <paramref name="allowTarget"/> before each request — the
        /// SSRF guard for URLs supplied by untrusted users (FR-237 watch tasks). A rejected target
        /// throws <see cref="HttpRequestException"/>.
        /// </summary>
        Task<string> DownloadTextValidatedAsync(string url, long maxBytes, Func<Uri, Task<bool>> allowTarget, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Production downloader over one shared HttpClient — reusing one client avoids port
    /// exhaustion per download. Non-success statuses and cap violations throw
    /// <see cref="HttpRequestException"/>; a timeout throws <see cref="TaskCanceledException"/>.
    /// </summary>
    internal sealed class HttpContentDownloader : IHttpContentDownloader
    {
        /// <summary>Cap for text content (the legacy quoteSettings.json import): generous, but bounded.</summary>
        internal const long MaxTextBytes = 16L * 1024 * 1024;

        /// <summary>Redirect hops followed before a download fails; matches common client defaults.</summary>
        private const int MaxRedirectHops = 10;

        private static readonly HttpClient Client = new();

        /// <summary>Redirect-following is disabled here so the validated path can check every hop itself.</summary>
        private static readonly HttpClient NoRedirectClient = new(new HttpClientHandler { AllowAutoRedirect = false });

        public async Task<string> DownloadTextAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
        {
            byte[] data = await DownloadBytesAsync(url, maxBytes, cancellationToken);
            return Encoding.UTF8.GetString(data);
        }

        public async Task<string> DownloadTextValidatedAsync(string url, long maxBytes, Func<Uri, Task<bool>> allowTarget, CancellationToken cancellationToken = default)
        {
            byte[] data = await DownloadBytesValidatedAsync(url, maxBytes, allowTarget, cancellationToken);
            return Encoding.UTF8.GetString(data);
        }

        public async Task<byte[]> DownloadBytesAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
        {
            using HttpResponseMessage response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            // The declared length is checked up front; the stream read below enforces the cap
            // even when the server does not declare one.
            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
                throw new HttpRequestException($"The response exceeds the {maxBytes}-byte download cap (declared {declared} bytes).");

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new HttpRequestException($"The response exceeds the {maxBytes}-byte download cap.");
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            return buffer.ToArray();
        }

        /// <summary>
        /// Redirect-following download with per-hop target validation. Redirects are followed
        /// manually (the shared client auto-follows blindly) so every hop can be checked.
        /// </summary>
        private static async Task<byte[]> DownloadBytesValidatedAsync(string url, long maxBytes, Func<Uri, Task<bool>> allowTarget, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? current))
                throw new HttpRequestException($"'{url}' is not an absolute URL.");

            for (int hop = 0; hop <= MaxRedirectHops; hop++)
            {
                if (!await allowTarget(current))
                    throw new HttpRequestException($"The download target '{current}' was rejected by the URL policy.");

                using HttpResponseMessage response = await NoRedirectClient.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
                    throw new HttpRequestException($"The response exceeds the {maxBytes}-byte download cap (declared {declared} bytes).");

                await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        throw new HttpRequestException($"The response exceeds the {maxBytes}-byte download cap.");
                    await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
                }
                return buffer.ToArray();
            }

            throw new HttpRequestException($"The download exceeded {MaxRedirectHops} redirect hops.");
        }

        private static bool IsRedirect(System.Net.HttpStatusCode statusCode) =>
            statusCode is System.Net.HttpStatusCode.MovedPermanently
                or System.Net.HttpStatusCode.Found
                or System.Net.HttpStatusCode.SeeOther
                or System.Net.HttpStatusCode.TemporaryRedirect
                or System.Net.HttpStatusCode.PermanentRedirect;
    }
}
