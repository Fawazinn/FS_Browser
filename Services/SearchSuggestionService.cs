using System.Net.Http;
using System.Text.Json;

namespace FSBrowser.Services;

/// <summary>
/// Fetches live Google Search autocomplete suggestions for the omnibox.
/// </summary>
public sealed class SearchSuggestionService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    public async Task<IReadOnlyList<string>> GetSuggestionsAsync(string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        try
        {
            string url = $"https://suggestqueries.google.com/complete/search?client=firefox&hl=en&q={Uri.EscapeDataString(query.Trim())}";
            using HttpResponseMessage response = await Http.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<string>();
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2)
            {
                return Array.Empty<string>();
            }

            JsonElement suggestionsElement = doc.RootElement[1];
            if (suggestionsElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            var results = new List<string>(6);
            foreach (JsonElement item in suggestionsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? text = item.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        results.Add(text);
                        if (results.Count >= 6)
                        {
                            break;
                        }
                    }
                }
            }

            return results;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
