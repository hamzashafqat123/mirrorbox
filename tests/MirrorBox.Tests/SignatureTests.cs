using MirrorBox.Core.S3;
using MirrorBox.Lab;

namespace MirrorBox.Tests;

/// <summary>The four examples in Amazon's "Signature Calculations for the Authorization Header: Transferring Payload in a Single Chunk".</summary>
public class SignatureTests
{
    private const string Empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    private const string Welcome = "44ce7dd67c959e0d3524ffac1771dfbba87d2b6b4b4e99e42034a8b803f8b072";

    // Published by Amazon as an example. They open nothing.
    private const string Id = "AKIAIOSFODNN7EXAMPLE";
    private const string Secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";

    public static TheoryData<string, string, string, string, string, string> Examples => new()
    {
        { "GET", "/test.txt", "", "range:bytes=0-9", Empty, "f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41" },
        { "PUT", "/test$file.text", "", "date:Fri, 24 May 2013 00:00:00 GMT|x-amz-storage-class:REDUCED_REDUNDANCY", Welcome, "98ad721746da40c64f1a55b78f14c238d841ea1380cd77a1b5971af0ece108bd" },
        { "GET", "/", "lifecycle=", "", Empty, "fea454ca298b7da1c68078a5d1bdbfbbe0d65c699e0f91ac7a200a0136783543" },
        { "GET", "/", "prefix=J&max-keys=2", "", Empty, "34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7" },
    };

    [Theory]
    [MemberData(nameof(Examples))]
    public void Client_and_test_server_reproduce_the_published_signatures(string method, string path, string query, string extra, string payload, string signature)
    {
        var parameters = Split(query, '&', '=');
        List<(string Name, string Value)> headers =
        [
            ("Host", "examplebucket.s3.amazonaws.com"), ("x-amz-content-sha256", payload), ("x-amz-date", "20130524T000000Z"), .. Split(extra, '|', ':'),
        ];
        var authorization = SignatureV4.Authorization(
            method, SignatureV4.EncodePath(path), parameters, headers, payload, new Credentials(Id, Secret), "us-east-1", new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero));
        Assert.StartsWith($"AWS4-HMAC-SHA256 Credential={Id}/20130524/us-east-1/s3/aws4_request,SignedHeaders=", authorization);
        Assert.EndsWith($",Signature={signature}", authorization);

        var signed = string.Join(';', headers.Select(header => header.Name.ToLowerInvariant()).Order(StringComparer.Ordinal));
        Assert.Contains($"SignedHeaders={signed},", authorization);
        Assert.Equal(signature, S3TestServer.ExpectedSignature(
            method, path.Replace("$", "%24"), parameters.Select(pair => KeyValuePair.Create(pair.Name, pair.Value)), signed,
            name => headers.Single(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value, payload, Secret, "20130524/us-east-1/s3/aws4_request", "20130524T000000Z"));
    }

    [Fact]
    public void Everything_but_letters_digits_and_four_signs_is_encoded() =>
        Assert.Equal("a/%C3%A4%20%2B%25~-._%2A%27%28%29/%F0%9F%93%A6", SignatureV4.EncodePath("a/ä +%~-._*'()/📦"));

    private static List<(string Name, string Value)> Split(string text, char between, char inside) =>
        text.Split(between, StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split(inside, 2)).Select(part => (part[0], part[1])).ToList();
}
