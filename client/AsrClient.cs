using System.Net.Http.Headers;
using System.Text.Json;

namespace TinyDictate;

internal sealed record AsrResult(string Text, string Language, double AudioSeconds, double InferenceSeconds);

/// <summary>Thin client for the local tinyasr-server (POST /inference, GET /health).</summary>
internal sealed class AsrClient : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        // Loopback only: no proxy, no redirects, a long enough timeout for a two-minute recording.
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
    })
    {
        Timeout = TimeSpan.FromSeconds(150),
    };

    public int Port { get; set; } = 8981;

    public string Endpoint => $"http://127.0.0.1:{Port}";

    public async Task<bool> HealthAsync(CancellationToken token)
    {
        try
        {
            using var response = await _http.GetAsync($"{Endpoint}/health", token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<AsrResult> TranscribeAsync(byte[] wav, string language, CancellationToken token)
    {
        using var form = new MultipartFormDataContent("----TinyDictate" + Guid.NewGuid().ToString("N"));
        var audio = new ByteArrayContent(wav);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "recording.wav");
        form.Add(new StringContent(language), "language");
        form.Add(new StringContent("json"), "response_format");

        using var response = await _http.PostAsync($"{Endpoint}/inference", form, token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"tinyasr-server HTTP {(int)response.StatusCode}: {Trim(body)}");
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var text = root.TryGetProperty("text", out var textElement) ? textElement.GetString() ?? "" : "";
        var lang = root.TryGetProperty("language", out var langElement) ? langElement.GetString() ?? language : language;
        var audioSeconds = root.TryGetProperty("audio_seconds", out var audioElement) ? audioElement.GetDouble() : 0;
        var inferenceSeconds = root.TryGetProperty("inference_seconds", out var inferenceElement) ? inferenceElement.GetDouble() : 0;
        return new AsrResult(text.Trim(), lang, audioSeconds, inferenceSeconds);
    }

    private static string Trim(string value) => value.Length <= 300 ? value : value[..300] + "…";

    public void Dispose() => _http.Dispose();
}
