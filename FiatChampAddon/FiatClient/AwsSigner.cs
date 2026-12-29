using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;

namespace FiatChamp;

/// <summary>
/// Signs requests to an AWS API Gateway with Signature Version 4.
/// https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_sigv-create-signed-request.html
/// </summary>
public partial class AwsSigner(ImmutableCredentials credentials, RegionEndpoint region, string service = "execute-api")
{
  private const string Algorithm = "AWS4-HMAC-SHA256";

  public async Task Sign(HttpRequestMessage request, DateTime utcNow)
  {
    var uri = request.RequestUri!;
    var timestamp = utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    var date = timestamp[..8];

    request.Headers.Host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
    request.Headers.TryAddWithoutValidation("X-Amz-Date", timestamp);

    if (!string.IsNullOrEmpty(credentials.Token))
      request.Headers.TryAddWithoutValidation("X-Amz-Security-Token", credentials.Token);

    var headers = request.Headers
      .Select(h => (Name: h.Key.ToLowerInvariant(), Value: string.Join(",", h.Value.Select(v => Spaces().Replace(v.Trim(), " ")))))
      .OrderBy(h => h.Name, StringComparer.Ordinal)
      .ToArray();

    var signedHeaders = string.Join(';', headers.Select(h => h.Name));
    var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync();

    var canonicalRequest = string.Join('\n',
      request.Method.Method,
      // The path as it is sent, with every segment escaped once more.
      string.Join('/', uri.AbsolutePath.Split('/').Select(Uri.EscapeDataString)),
      string.Join('&', uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Order(StringComparer.Ordinal)),
      string.Concat(headers.Select(h => $"{h.Name}:{h.Value}\n")),
      signedHeaders,
      Hash(body));

    var scope = $"{date}/{region.SystemName}/{service}/aws4_request";
    var stringToSign = string.Join('\n', Algorithm, timestamp, scope, Hash(Encoding.UTF8.GetBytes(canonicalRequest)));

    var key = Encoding.UTF8.GetBytes("AWS4" + credentials.SecretKey);
    foreach (var part in new[] { date, region.SystemName, service, "aws4_request" })
      key = Hmac(key, part);

    request.Headers.TryAddWithoutValidation("Authorization",
      $"{Algorithm} Credential={credentials.AccessKey}/{scope}, SignedHeaders={signedHeaders}, " +
      $"Signature={Convert.ToHexStringLower(Hmac(key, stringToSign))}");
  }

  private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

  private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

  [GeneratedRegex(" +")]
  private static partial Regex Spaces();
}
