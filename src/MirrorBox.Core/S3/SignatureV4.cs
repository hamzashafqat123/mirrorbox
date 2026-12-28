using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MirrorBox.Core.S3;

/// <summary>
/// AWS Signature Version 4 for requests with an Authorization header, written from Amazon's description
/// ("Signature calculations for the Authorization header") and tested with the four examples in it.
/// </summary>
public static class SignatureV4
{
    public const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    private const string Algorithm = "AWS4-HMAC-SHA256";

    /// <param name="path">The path as it is sent, already encoded. It is not normalised: "a//b" and "a/../b" are different objects.</param>
    /// <param name="headers">All headers to sign. "host" and every "x-amz-" header must be among them.</param>
    public static string Authorization(
        string method,
        string path,
        IEnumerable<(string Name, string Value)> query,
        IEnumerable<(string Name, string Value)> headers,
        string payloadHash,
        Credentials credentials,
        string region,
        DateTimeOffset time)
    {
        var signed = headers.Select(header => (Name: header.Name.ToLowerInvariant(), Value: header.Value.Trim())).OrderBy(header => header.Name, StringComparer.Ordinal).ToList();
        var names = string.Join(';', signed.Select(header => header.Name));
        var canonical = string.Join('\n', [method, path, Query(query), .. signed.Select(header => $"{header.Name}:{header.Value}"), "", names, payloadHash]);
        var day = time.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var scope = $"{day}/{region}/s3/aws4_request";
        var toSign = $"{Algorithm}\n{Timestamp(time)}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";

        var key = Encoding.UTF8.GetBytes("AWS4" + credentials.SecretAccessKey);
        foreach (var step in (string[])[day, region, "s3", "aws4_request", toSign])
        {
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(step));
        }

        return $"{Algorithm} Credential={credentials.AccessKeyId}/{scope},SignedHeaders={names},Signature={Hex(key)}";
    }

    public static string Timestamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The query in the order that is signed. It is also sent like this.</summary>
    public static string Query(IEnumerable<(string Name, string Value)> query) => string.Join('&', query
        .Select(pair => (Name: Encode(pair.Name), Value: Encode(pair.Value)))
        .OrderBy(pair => pair.Name, StringComparer.Ordinal).ThenBy(pair => pair.Value, StringComparer.Ordinal)
        .Select(pair => $"{pair.Name}={pair.Value}"));

    public static string EncodePath(string path) => string.Join('/', path.Split('/').Select(Encode));

    /// <summary>Every byte except letters, digits and "-._~" becomes %XX.</summary>
    public static string Encode(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
            {
                result.Append((char)b);
            }
            else
            {
                result.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return result.ToString();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
