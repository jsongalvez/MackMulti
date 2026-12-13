using MackMultiBot.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Net.Http.Headers;

namespace MackMultiBot.Services
{
	public sealed record BeatmapTagCount(int TagId, string Name, int Count);

	public sealed record BeatmapTagsResult(
		int BeatmapId,
		int BeatmapSetId,
		string Artist,
		string Title,
		string Version,
		IReadOnlyList<BeatmapTagCount> Tags);

	/// <summary>
	/// Fetches osu! API v2 community beatmap user tags (top_tag_ids + /api/v2/tags).
	/// OsuSharp does not expose /api/v2/tags or top_tag_ids, and GET /api/v2/beatmaps/{id}
	/// omits top_tag_ids, so this service resolves the set via /api/v2/beatmapsets/{setId}.
	/// </summary>
	public sealed class BeatmapTagService(string clientId, string clientSecret)
	{
		private static readonly HttpClient Http = new()
		{
			Timeout = TimeSpan.FromSeconds(15)
		};

		private readonly SemaphoreSlim _tokenLock = new(1, 1);
		private readonly SemaphoreSlim _catalogLock = new(1, 1);

		private string? _accessToken;
		private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

		private Dictionary<int, string> _tagCatalog = [];
		private DateTimeOffset _catalogExpiresAt = DateTimeOffset.MinValue;

		public async Task<BeatmapTagsResult?> GetBeatmapTagsAsync(int beatmapId, int? beatmapSetId = null, CancellationToken cancellationToken = default)
		{
			if (beatmapId <= 0)
				return null;

			int setId = beatmapSetId ?? 0;
			if (setId <= 0)
			{
				var beatmapJson = await GetJsonAsync($"https://osu.ppy.sh/api/v2/beatmaps/{beatmapId}", cancellationToken);
				if (beatmapJson == null)
					return null;

				setId = beatmapJson.Value<int?>("beatmapset_id") ?? 0;
				if (setId <= 0)
					return null;
			}

			var setJson = await GetJsonAsync($"https://osu.ppy.sh/api/v2/beatmapsets/{setId}", cancellationToken);
			if (setJson == null)
				return null;

			var beatmaps = setJson["beatmaps"] as JArray;
			var beatmapObj = beatmaps?.OfType<JObject>().FirstOrDefault(b => b.Value<int?>("id") == beatmapId);
			if (beatmapObj == null)
				return null;

			string artist = setJson.Value<string>("artist") ?? string.Empty;
			string title = setJson.Value<string>("title") ?? string.Empty;
			string version = beatmapObj.Value<string>("version") ?? string.Empty;

			var rawTopTags = (beatmapObj["top_tag_ids"] as JArray)?
				.OfType<JObject>()
				.Select(t => (TagId: t.Value<int?>("tag_id") ?? 0, Count: t.Value<int?>("count") ?? 0))
				.Where(t => t.TagId > 0 && t.Count > 0)
				.ToList() ?? [];

			if (rawTopTags.Count == 0)
				return new BeatmapTagsResult(beatmapId, setId, artist, title, version, []);

			var catalog = await GetTagCatalogAsync(forceRefresh: false, cancellationToken);
			if (rawTopTags.Any(t => !catalog.ContainsKey(t.TagId)))
				catalog = await GetTagCatalogAsync(forceRefresh: true, cancellationToken);

			var resolved = rawTopTags
				.Select(t => new BeatmapTagCount(
					t.TagId,
					catalog.TryGetValue(t.TagId, out var name) ? name : $"tag#{t.TagId}",
					t.Count))
				.OrderByDescending(t => t.Count)
				.ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
				.ToList();

			return new BeatmapTagsResult(beatmapId, setId, artist, title, version, resolved);
		}

		public static string FormatTagsReply(BeatmapTagsResult result, int maxTags = 8, int maxLength = 400)
		{
			string mapLabel = string.IsNullOrWhiteSpace(result.Artist)
				? $"{result.Title} [{result.Version}]"
				: $"{result.Artist} - {result.Title} [{result.Version}]";

			string mapLink = $"[https://osu.ppy.sh/b/{result.BeatmapId} {mapLabel}]";

			if (result.Tags.Count == 0)
				return $"No user tags found for {mapLink}.";

			string prefix = $"";
			List<string> rendered = [];
			int currentLength = prefix.Length;

			foreach (var tag in result.Tags.Take(maxTags))
			{
				string token = $"{tag.Name} ({tag.Count})";
				int addedLength = (rendered.Count > 0 ? 2 : 0) + token.Length;

				if (rendered.Count > 0 && currentLength + addedLength > maxLength)
					break;

				rendered.Add(token);
				currentLength += addedLength;
			}

			int remaining = result.Tags.Count - rendered.Count;
			string suffix = remaining > 0 ? $" (+{remaining} more)" : string.Empty;
			if (currentLength + suffix.Length > maxLength)
				suffix = string.Empty;

			return prefix + string.Join(", ", rendered) + suffix;
		}

		private async Task<Dictionary<int, string>> GetTagCatalogAsync(bool forceRefresh, CancellationToken cancellationToken)
		{
			if (!forceRefresh && _tagCatalog.Count > 0 && DateTimeOffset.UtcNow < _catalogExpiresAt)
				return _tagCatalog;

			await _catalogLock.WaitAsync(cancellationToken);
			try
			{
				if (!forceRefresh && _tagCatalog.Count > 0 && DateTimeOffset.UtcNow < _catalogExpiresAt)
					return _tagCatalog;

				var json = await GetJsonAsync("https://osu.ppy.sh/api/v2/tags", cancellationToken);
				var tags = json?["tags"] as JArray;
				if (tags == null)
					return _tagCatalog;

				Dictionary<int, string> updated = [];
				foreach (var item in tags.OfType<JObject>())
				{
					int id = item.Value<int?>("id") ?? 0;
					string? name = item.Value<string>("name");
					if (id > 0 && !string.IsNullOrWhiteSpace(name))
						updated[id] = name;
				}

				if (updated.Count > 0)
				{
					_tagCatalog = updated;
					_catalogExpiresAt = DateTimeOffset.UtcNow.AddHours(24);
					Logger.Log(LogLevel.Trace, $"BeatmapTagService: Cached {updated.Count} osu! v2 tags");
				}

				return _tagCatalog;
			}
			finally
			{
				_catalogLock.Release();
			}
		}

		// Share the existing public-scope osu! client. A completed game is not a closed match.
		internal async Task<bool?> HasMatchEndedAsync(long matchId, CancellationToken cancellationToken)
		{
			var json = await GetJsonAsync($"https://osu.ppy.sh/api/v2/matches/{matchId}?limit=1", cancellationToken);
			if (json?["match"] is not JObject match || match["id"]?.Type != JTokenType.Integer || match.Value<long>("id") != matchId)
				return null;

			var end = match["end_time"];
			return end?.Type switch
			{
				JTokenType.Null => false,
				JTokenType.Date when (DateTimeOffset)end <= DateTimeOffset.UtcNow => true,
				_ => null
			};
		}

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
