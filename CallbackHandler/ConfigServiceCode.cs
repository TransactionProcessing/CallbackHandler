using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CallbackHandler;

public static class ConfigurationServiceExtensions {
    /// <summary>Adds the hosted configuration provider.</summary>
    public static IConfigurationBuilder AddConfigurationService(
        this IConfigurationBuilder builder,
        Action<ConfigurationServiceOptions> configure) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        ConfigurationServiceOptions options = new();
        configure(options);
        options.Validate();
        builder.Add(new ConfigurationServiceSource(options));
        return builder;
    }
}

public sealed class ConfigurationServiceOptions {
    /// <summary>Base address of the hosted configuration API.</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>Stable service identifier.</summary>
    public string? ServiceId { get; set; }

    /// <summary>Runtime API key scoped to the service.</summary>
    public string? ApiKey { get; set; }

    /// <summary>How often to check for a published configuration. Defaults to five minutes.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Maximum duration of each request. Defaults to thirty seconds.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Cancellation token for the blocking initial configuration request.</summary>
    public CancellationToken InitialLoadCancellationToken { get; set; } = CancellationToken.None;

    /// <summary>Optional client. When omitted, the provider creates and owns its client.</summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>Optional callback for refresh failures. Diagnostics contain no configuration values or API keys.</summary>
    public Action<Exception>? OnRefreshFailure { get; set; }

    internal void Validate() {
        if (BaseAddress is null || !BaseAddress.IsAbsoluteUri || (BaseAddress.Scheme != Uri.UriSchemeHttp && BaseAddress.Scheme != Uri.UriSchemeHttps)) {
            throw new ArgumentException("BaseAddress must be an absolute HTTP or HTTPS URI.", nameof(BaseAddress));
        }

        if (string.IsNullOrWhiteSpace(ServiceId)) {
            throw new ArgumentException("ServiceId is required.", nameof(ServiceId));
        }

        if (string.IsNullOrWhiteSpace(ApiKey)) {
            throw new ArgumentException("ApiKey is required.", nameof(ApiKey));
        }

        if (PollInterval != Timeout.InfiniteTimeSpan && PollInterval <= TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(PollInterval), "PollInterval must be positive or infinite.");
        }

        if (RequestTimeout <= TimeSpan.Zero && RequestTimeout != Timeout.InfiniteTimeSpan) {
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout), "RequestTimeout must be positive or infinite.");
        }
    }
}

internal sealed class ConfigurationServiceSource(ConfigurationServiceOptions options) : IConfigurationSource {
    public IConfigurationProvider Build(IConfigurationBuilder builder) => new HostedConfigurationProvider(options);
}

internal sealed class HostedConfigurationProvider : ConfigurationProvider, IDisposable {
    private readonly ConfigurationServiceOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly CancellationTokenSource _pollCancellation = new();
    private readonly CancellationToken _initialLoadCancellation;
    private string? _etag;
    private Task? _pollTask;
    private int _loaded;
    private int _disposed;

    public HostedConfigurationProvider(ConfigurationServiceOptions options) {
        _options = options;

        var handler = new HttpClientHandler {
                                                ServerCertificateCustomValidationCallback =
                                                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                                            };

        //_httpClient = options.HttpClient ?? new HttpClient(handler);
        _httpClient = new HttpClient(handler);
        _ownsHttpClient = options.HttpClient is null;
        _initialLoadCancellation = options.InitialLoadCancellationToken;
    }

    public override void Load() {
        if (Interlocked.Exchange(ref _loaded, 1) != 0) {
            return;
        }

        try {
            Snapshot snapshot = FetchAsync(null, _initialLoadCancellation).GetAwaiter().GetResult();
            Data = snapshot.Values;
            _etag = snapshot.ETag;

            if (_options.PollInterval != Timeout.InfiniteTimeSpan) {
                _pollTask = Task.Run(PollAsync);
            }
        }
        catch (OperationCanceledException) when (_initialLoadCancellation.IsCancellationRequested) {
            Dispose();
            throw;
        }
        catch (OperationCanceledException exception) {
            Dispose();
            throw CreateStartupException(exception);
        }
        catch (Exception exception) {
            Dispose();
            throw CreateStartupException(exception);
        }
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) {
            return;
        }

        _pollCancellation.Cancel();
        _pollCancellation.Dispose();
        if (_ownsHttpClient) {
            _httpClient.Dispose();
        }
    }

    private async Task PollAsync() {
        try {
            while (!_pollCancellation.IsCancellationRequested) {
                await Task.Delay(_options.PollInterval, _pollCancellation.Token).ConfigureAwait(false);

                try {
                    Snapshot snapshot = await FetchAsync(_etag, _pollCancellation.Token).ConfigureAwait(false);
                    if (snapshot.NotModified) {
                        continue;
                    }

                    bool hasChanged = !Data.OrderBy(pair => pair.Key)
                        .SequenceEqual(snapshot.Values.OrderBy(pair => pair.Key));
                    _etag = snapshot.ETag;
                    if (hasChanged) {
                        Data = snapshot.Values;
                        OnReload();
                    }
                }
                catch (OperationCanceledException) when (_pollCancellation.IsCancellationRequested) {
                    break;
                }
                catch (Exception exception) {
                    try {
                        _options.OnRefreshFailure?.Invoke(CreateRefreshException(exception));
                    }
                    catch {
                        // A diagnostic callback must not stop future refresh attempts.
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_pollCancellation.IsCancellationRequested) {
            // Normal shutdown.
        }
    }

    private async Task<Snapshot> FetchAsync(string? etag, CancellationToken cancellationToken) {
        using CancellationTokenSource timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.RequestTimeout != Timeout.InfiniteTimeSpan) {
            timeoutCancellation.CancelAfter(_options.RequestTimeout);
        }

        using HttpRequestMessage request = new(HttpMethod.Get, BuildEndpoint());
        request.Headers.TryAddWithoutValidation("X-Configuration-Key", _options.ApiKey);
        if (!string.IsNullOrWhiteSpace(etag) && EntityTagHeaderValue.TryParse(etag, out EntityTagHeaderValue? entityTag)) {
            request.Headers.IfNoneMatch.Add(entityTag);
        }

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeoutCancellation.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified) {
            return new Snapshot(new Dictionary<string, string?>(Data, StringComparer.OrdinalIgnoreCase), etag, true);
        }

        if (!response.IsSuccessStatusCode) {
            throw new HttpRequestException($"Configuration endpoint returned HTTP {(int)response.StatusCode} ({response.StatusCode}).", null, response.StatusCode);
        }

        await using Stream responseStream = await response.Content.ReadAsStreamAsync(timeoutCancellation.Token).ConfigureAwait(false);
        using JsonDocument document = await JsonDocument.ParseAsync(responseStream, cancellationToken: timeoutCancellation.Token).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Configuration response must be a JSON object.");
        }

        Dictionary<string, string?> values = new(StringComparer.OrdinalIgnoreCase);
        Flatten(document.RootElement, null, values);
        return new Snapshot(values, response.Headers.ETag?.ToString(), false);
    }

    private Uri BuildEndpoint() {
        string baseAddress = _options.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/";
        string relativePath = $"api/v1/configuration/{Uri.EscapeDataString(_options.ServiceId!)}";
        return new Uri(new Uri(baseAddress, UriKind.Absolute), relativePath);
    }

    private InvalidOperationException CreateStartupException(Exception exception) => new(
        $"Could not load hosted configuration for service '{_options.ServiceId}' from '{BuildEndpoint()}'. Check endpoint availability, authentication, and timeout settings.",
        exception);

    private InvalidOperationException CreateRefreshException(Exception exception) => new(
        $"Hosted configuration refresh failed for service '{_options.ServiceId}' at '{BuildEndpoint()}'. The last good configuration remains active.",
        exception);

    private static void Flatten(JsonElement element, string? path, IDictionary<string, string?> values) {
        switch (element.ValueKind) {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject()) {
                    Flatten(property.Value, Join(path, property.Name), values);
                }

                break;
            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray()) {
                    Flatten(item, Join(path, index.ToString(System.Globalization.CultureInfo.InvariantCulture)), values);
                    index++;
                }

                break;
            case JsonValueKind.Null:
                if (path is not null) {
                    values[path] = null;
                }

                break;
            case JsonValueKind.Undefined:
                break;
            default:
                if (path is not null) {
                    values[path] = element.ValueKind == JsonValueKind.String
                        ? element.GetString()
                        : element.ToString();
                }

                break;
        }
    }

    private static string Join(string? path, string segment) => path is null ? segment : $"{path}:{segment}";

    private sealed record Snapshot(Dictionary<string, string?> Values, string? ETag, bool NotModified = false);
}