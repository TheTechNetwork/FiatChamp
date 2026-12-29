using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Serilog;

namespace FiatChamp;

/// <summary>A request that got no answer, or an answer that is not a success or not the expected JSON.</summary>
public class ApiException : Exception
{
  public HttpStatusCode? StatusCode { get; }
  public string? ResponseBody { get; }

  public ApiException(string message, HttpStatusCode? statusCode, string? responseBody, Exception? inner = null)
    : base(message, inner)
  {
    StatusCode = statusCode;
    ResponseBody = responseBody;
  }
}

/// <summary>Sends requests and reads the JSON that comes back.</summary>
public class ApiClient
{
  private readonly HttpClient _httpClient;

  public ApiClient(bool retry = false, bool keepCookies = false)
  {
    HttpMessageHandler handler = new SocketsHttpHandler
    {
      UseCookies = keepCookies,
      AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
      // The clients live as long as the app, so make them notice DNS changes.
      PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };

    _httpClient = new HttpClient(retry ? new RetryHandler { InnerHandler = handler } : handler);
  }

  /// <summary>Joins the URL, the escaped path segments and the escaped query parameters.</summary>
  public static Uri BuildUri(string url, IEnumerable<string>? segments = null,
    IEnumerable<KeyValuePair<string, object>>? query = null)
  {
    var result = new StringBuilder(url.TrimEnd('/'));

    foreach (var segment in segments ?? [])
      result.Append('/').AppendJoin('/', segment.Split('/').Select(Uri.EscapeDataString));

    var separator = '?';
    foreach (var (name, value) in query ?? [])
    {
      result.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(ToText(value)));
      separator = '&';
    }

    return new Uri(result.ToString());
  }

  public Task<T> Get<T>(Uri uri, IEnumerable<KeyValuePair<string, object>>? headers = null, AwsSigner? signer = null)
  {
    // The API wants a content type, also on signed requests without a body.
    return Send<T>(HttpMethod.Get, uri, signer == null ? null : JsonContent(""), headers, signer);
  }

  public Task<T> GetWithToken<T>(Uri uri, string token)
  {
    return Send<T>(HttpMethod.Get, uri, null, null, null, new AuthenticationHeaderValue("Bearer", token));
  }

  public Task<T> PostJson<T>(Uri uri, object data, IEnumerable<KeyValuePair<string, object>>? headers = null,
    AwsSigner? signer = null)
  {
    var content = JsonContent(JsonConvert.SerializeObject(data));

    if (signer == null)
      content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

    return Send<T>(HttpMethod.Post, uri, content, headers, signer);
  }

  public Task<T> PostForm<T>(Uri uri, IEnumerable<KeyValuePair<string, object>> fields)
  {
    var content = new FormUrlEncodedContent(
      fields.Select(field => KeyValuePair.Create(field.Key, ToText(field.Value))));

    return Send<T>(HttpMethod.Post, uri, content, null, null);
  }

  private async Task<T> Send<T>(HttpMethod method, Uri uri, HttpContent? content,
    IEnumerable<KeyValuePair<string, object>>? headers, AwsSigner? signer, AuthenticationHeaderValue? authorization = null)
  {
    using var request = new HttpRequestMessage(method, uri);
    request.Content = content;
    request.Headers.Authorization = authorization;

    foreach (var (name, value) in headers ?? [])
      request.Headers.TryAddWithoutValidation(name, ToText(value));

    if (signer != null)
      await signer.Sign(request, DateTime.UtcNow);

    var call = $"{method} {uri.GetLeftPart(UriPartial.Path)}";
    HttpStatusCode? status = null;
    string? body = null;

    try
    {
      using var response = await _httpClient.SendAsync(request);
      status = response.StatusCode;
      body = await response.Content.ReadAsStringAsync();

      if (!response.IsSuccessStatusCode)
        throw new ApiException($"Call failed with status code {(int)status} ({response.ReasonPhrase}): {call}", status, body);

      return JsonConvert.DeserializeObject<T>(body)
             ?? throw new ApiException($"Call returned an empty answer: {call}", status, body);
    }
    catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
    {
      throw new ApiException($"Call failed. {e.Message}: {call}", status, body, e);
    }
  }

  private static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

  private static string ToText(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

  private class RetryHandler : DelegatingHandler
  {
    private static readonly TimeSpan[] Delays =
      [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
      CancellationToken cancellationToken)
    {
      foreach (var delay in Delays)
      {
        string problem;

        try
        {
          var response = await base.SendAsync(request, cancellationToken);

          if (response.IsSuccessStatusCode)
            return response;

          problem = response.StatusCode.ToString();
          response.Dispose();
        }
        catch (HttpRequestException e)
        {
          problem = e.StatusCode?.ToString() ?? e.Message;
        }

        Log.Warning("Error connecting to {0}. Result: {1}. Retrying in {2}", request.RequestUri, problem, delay);
        await Task.Delay(delay, cancellationToken);
      }

      return await base.SendAsync(request, cancellationToken);
    }
  }
}
