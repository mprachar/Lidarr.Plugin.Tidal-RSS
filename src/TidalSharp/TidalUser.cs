using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TidalSharp.Data;
using TidalSharp.Exceptions;

namespace TidalSharp;

[JsonObject(MemberSerialization.OptIn)]
public class TidalUser
{
    [JsonConstructor]
    internal TidalUser(OAuthTokenData data, string? jsonPath, bool isPkce, DateTime? expirationDate)
    {
        _data = data;
        _jsonPath = jsonPath;
        ExpirationDate = expirationDate ?? DateTime.MinValue;
        IsPkce = isPkce;
    }

    internal async Task GetSession(API api, CancellationToken token = default)
    {
        JObject result = await api.Call(HttpMethod.Get, "sessions", token: token);

        try
        {
            _sessionInfo = result.ToObject<SessionInfo>();
        }
        catch
        {
            throw new APIException("Invalid response for session info.");
        }
    }

    internal async Task RefreshOAuthTokenData(OAuthTokenData data, CancellationToken token = default)
    {
        if (_data == null)
            throw new InvalidOperationException("Attempting to refresh a user with no existing data.");

        _data.AccessToken = data.AccessToken;
        _data.ExpiresIn = data.ExpiresIn;

        DateTime now = DateTime.UtcNow;
        ExpirationDate = now.AddSeconds(data.ExpiresIn);

        await WriteToFile(token);
    }

    internal void UpdateJsonPath(string? jsonPath) => _jsonPath = jsonPath;

    internal async Task WriteToFile(CancellationToken token = default)
    {
        if (_jsonPath != null)
            await File.WriteAllTextAsync(_jsonPath, JsonConvert.SerializeObject(this), token);
    }

    private string? _jsonPath;

    [JsonProperty("Data")]
    private OAuthTokenData _data;
    private SessionInfo? _sessionInfo;

    [JsonProperty("ExpirationDate")]
    public DateTime ExpirationDate { get; private set; } = DateTime.MinValue;

    [JsonProperty("IsPkce")]
    public bool IsPkce { get; init; }

    public string AccessToken => _data.AccessToken;
    public string RefreshToken => _data.RefreshToken;
    public string TokenType => _data.TokenType;

    public long UserId => _data.UserId;
    // The session lookup can lag behind the user being made active (a fresh login,
    // or a stored user just loaded), and Tidal rejects any call with an empty
    // countryCode. The OAuth data carries the same country, so use it until then.
    public string CountryCode => !string.IsNullOrEmpty(_sessionInfo?.CountryCode)
        ? _sessionInfo!.CountryCode
        : _data?.User?.CountryCode ?? "";
    public string SessionID => _sessionInfo?.SessionId ?? "";
}
