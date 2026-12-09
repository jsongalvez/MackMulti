using MackMultiBot.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Net.Http.Headers;

namespace MackMultiBot.Services
{
	public sealed class BeatmapTagService(string clientId, string clientSecret)
	{
		private static readonly HttpClient Http = new()
		{
			Timeout = TimeSpan.FromSeconds(15)
		};

		private readonly SemaphoreSlim _tokenLock = new(1, 1);

		private string? _accessToken;
		private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

		private async Task<JObject?> GetJsonAsync(string url, CancellationToken cancellationToken)
		{
			for (int attempt = 0; attempt < 2; attempt++)
			{
				string? token = await GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken);
				if (string.IsNullOrEmpty(token))
					return null;

				using var request = new HttpRequestMessage(HttpMethod.Get, url);
				request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
				request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

				using var response = await Http.SendAsync(request, cancellationToken);
				if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
					continue;

				if (response.StatusCode == HttpStatusCode.NotFound)
					return null;

				if (!response.IsSuccessStatusCode)
				{
					Logger.Log(LogLevel.Warn, $"BeatmapTagService: GET {url} returned {(int)response.StatusCode}");
					return null;
				}

				string payload = await response.Content.ReadAsStringAsync(cancellationToken);
				return JsonConvert.DeserializeObject<JObject>(payload);
			}

			return null;
		}

		private async Task<string?> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
		{
			if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
				return _accessToken;

			await _tokenLock.WaitAsync(cancellationToken);
			try
			{
				if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
					return _accessToken;

				using var content = new FormUrlEncodedContent(new Dictionary<string, string>
				{
					["client_id"] = clientId,
					["client_secret"] = clientSecret,
					["grant_type"] = "client_credentials",
					["scope"] = "public"
				});

				using var response = await Http.PostAsync("https://osu.ppy.sh/oauth/token", content, cancellationToken);
				if (!response.IsSuccessStatusCode)
				{
					Logger.Log(LogLevel.Error, $"BeatmapTagService: OAuth token request failed with {(int)response.StatusCode}");
					return null;
				}

				string payload = await response.Content.ReadAsStringAsync(cancellationToken);
				var json = JsonConvert.DeserializeObject<JObject>(payload);
				string? token = json?.Value<string>("access_token");
				int expiresIn = json?.Value<int?>("expires_in") ?? 3600;

				if (string.IsNullOrEmpty(token))
					return null;

				_accessToken = token;
				_tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
				return _accessToken;
			}
			finally
			{
				_tokenLock.Release();
			}
		}
	}
}
