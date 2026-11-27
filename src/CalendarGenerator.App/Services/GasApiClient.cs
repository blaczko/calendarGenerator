using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace CalendarGenerator.App.Services;

/// <summary>
/// Calls Apps Script via the Cloudflare Pages /api proxy (avoids /exec POST→GET redirects).
/// </summary>
public static class GasApiClient
{
    public const string PagesApiUrl = "https://naptar-web.pages.dev/api";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    public static Task MarkClientReviewAsync(string orderId, CancellationToken ct = default) =>
        SetOrderStatusAsync(orderId, "CLIENT_REVIEW", ct);

    public static async Task SetOrderStatusAsync(
        string orderId,
        string status,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(orderId))
            throw new ArgumentException("Hiányzó rendelésszám.", nameof(orderId));
        if (string.IsNullOrWhiteSpace(status))
            throw new ArgumentException("Hiányzó státusz.", nameof(status));

        var result = await PostAsync(
            "setOrderStatus",
            [orderId.Trim(), status.Trim().ToUpperInvariant()],
            ct);

        if (result is null)
            return;

        // Optional sanity check when GAS returns { ok, orderId, status }.
        if (result.Value.TryGetProperty("status", out var st)
            && st.ValueKind == JsonValueKind.String
            && !string.Equals(st.GetString(), status, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Státusz nem egyezik: várt {status}, kapott {st.GetString()}.");
        }
    }

    private static async Task<JsonElement?> PostAsync(
        string action,
        object[] args,
        CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { action, args });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync(PagesApiUrl, content, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException($"Üres API válasz (HTTP {(int)response.StatusCode}).");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                $"Érvénytelen API válasz (HTTP {(int)response.StatusCode}): {text[..Math.Min(180, text.Length)]}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!response.IsSuccessStatusCode
                || (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False))
            {
                var err = root.TryGetProperty("error", out var e) ? e.GetString() : text;
                throw new InvalidOperationException(err ?? $"API hiba (HTTP {(int)response.StatusCode}).");
            }

            if (root.TryGetProperty("result", out var result))
                return result.Clone();
            return null;
        }
    }
}
