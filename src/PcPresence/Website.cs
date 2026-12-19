using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace PcPresence;

/// <summary>Requests to the website (POST /api/watching, the same as before) and to GitHub.</summary>
public static class Website
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("pc-presence");
        return http;
    }

    /// <summary>Sends the video (or null: nothing is watched); returns the stored thumbnail's hash, or null.</summary>
    public static async Task<string?> SendAsync(string site, string token, string device, JsonObject? item)
    {
        var body = new JsonObject { ["device"] = device, ["item"] = item };
        using var request = new HttpRequestMessage(HttpMethod.Post, site + "/api/watching")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new WebsiteException("Token not accepted");
        if (!response.IsSuccessStatusCode) throw new WebsiteException($"Website answered {(int)response.StatusCode}");
        try
        {
            var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            string? thumb = answer?["thumb"]?.GetValue<string>();
            return string.IsNullOrEmpty(thumb) ? null : thumb;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Checks address and token without changing anything (GET /api/watching-now).</summary>
    public static async Task TestAsync(string site, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, site + "/api/watching-now");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        // The website answers 404 to a wrong token on purpose (it doesn't reveal the address).
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
            throw new WebsiteException("Token not accepted");
        if (!response.IsSuccessStatusCode) throw new WebsiteException($"Website answered {(int)response.StatusCode}");
    }

    public static async Task<JsonNode?> GetJsonAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>A short, readable reason for a failed request.</summary>
    public static string Reason(Exception e) => e switch
    {
        WebsiteException w => w.Message,
        TaskCanceledException => "Website didn't answer",
        HttpRequestException => "Website not reachable",
        _ => e.Message,
    };
}

public sealed class WebsiteException(string message) : Exception(message);
