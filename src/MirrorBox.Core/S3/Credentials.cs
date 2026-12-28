namespace MirrorBox.Core.S3;

/// <summary>A class and not a record, so that no log line can print the secret by accident.</summary>
public sealed class Credentials(string accessKeyId, string secretAccessKey, string? sessionToken = null)
{
    private const string IdName = "aws_access_key_id";
    private const string SecretName = "aws_secret_access_key";
    private const string TokenName = "aws_session_token";

    public string AccessKeyId { get; } = accessKeyId;

    public string SecretAccessKey { get; } = secretAccessKey;

    public string? SessionToken { get; } = sessionToken;

    public override string ToString() => "(credentials)";

    /// <summary>Reads lines of the form <c>name = value</c>. A file in the format of the AWS tools works if it has one profile.</summary>
    public static Credentials FromFile(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(path).Select(line => line.Trim()))
        {
            var equals = line.IndexOf('=');
            if (equals > 0 && line[0] is not ('#' or ';') && !values.TryAdd(line[..equals].Trim(), line[(equals + 1)..].Trim()))
            {
                throw new StoreException("The credentials file has a name twice. It must have exactly one profile.");
            }
        }

        return From(name => values.GetValueOrDefault(name), $"in the credentials file. It needs lines with {IdName} and {SecretName}");
    }

    public static Credentials FromEnvironment(Func<string, string?> variable) => From(
        name => variable(name.ToUpperInvariant()),
        $"in the environment. Set {IdName.ToUpperInvariant()} and {SecretName.ToUpperInvariant()}, or name a file with --credentials-file");

    private static Credentials From(Func<string, string?> find, string where)
    {
        var token = find(TokenName);
        return find(IdName) is { Length: > 0 } id && find(SecretName) is { Length: > 0 } secret
            ? new Credentials(id, secret, string.IsNullOrEmpty(token) ? null : token)
            : throw new StoreException($"There are no credentials {where}.");
    }
}
