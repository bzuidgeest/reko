namespace Reko.Modern.Protocol;

public sealed record ConnectionOptions(string Endpoint, string AccessToken)
{
    public static ConnectionOptions FromEnvironment() => new(
        Environment.GetEnvironmentVariable("REKO_HOST_ENDPOINT") ?? WireProtocol.DefaultEndpoint,
        Environment.GetEnvironmentVariable("REKO_HOST_TOKEN")
            ?? throw new InvalidOperationException("Set REKO_HOST_TOKEN to the host's access token."));

    public void Validate()
    {
        ValidateEndpoint(Endpoint);
        if (string.IsNullOrWhiteSpace(AccessToken) || AccessToken.Length > 128)
            throw new ArgumentException("The host access token must contain between 1 and 128 characters and must not be whitespace.");
    }

    public static void ValidateEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != "tcp" || uri.Host != "127.0.0.1"
            || uri.Port < 1 || uri.Port > 65535
            || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("Use a loopback endpoint of the form tcp://127.0.0.1:PORT.");
        }
    }
}
