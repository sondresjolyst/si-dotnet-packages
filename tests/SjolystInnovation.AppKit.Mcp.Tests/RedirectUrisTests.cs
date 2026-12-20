using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed class RedirectUrisTests
{
    [Theory]
    [InlineData("http://localhost:53123/callback", "http://localhost/callback")]
    [InlineData("http://localhost/callback", "http://localhost/callback")]
    [InlineData("http://127.0.0.1:1/callback", "http://127.0.0.1/callback")]
    [InlineData("http://127.0.0.1:65535/callback", "http://127.0.0.1/callback")]
    [InlineData("http://[::1]:5000/callback", "http://[::1]/callback")]
    [InlineData("http://localhost:53123/callback", "http://localhost:6274/callback")]
    [InlineData("http://localhost/callback", "http://localhost:6274/callback")]
    [InlineData("http://localhost:53123/callback?a=1", "http://localhost/callback?a=1")]
    [InlineData("http://localhost:53123", "http://localhost")]
    [InlineData("https://claude.ai/api/mcp/auth_callback", "https://claude.ai/api/mcp/auth_callback")]
    public void Matches(string requested, string allowed)
    {
        Assert.True(McpRedirectUris.Matches(requested, allowed));
    }

    [Theory]
    // https stays exact, also on loopback.
    [InlineData("https://claude.ai:8443/api/mcp/auth_callback", "https://claude.ai/api/mcp/auth_callback")]
    [InlineData("https://localhost:8443/callback", "https://localhost/callback")]
    // The host must be the loopback name itself.
    [InlineData("http://localhost.evil.com:123/callback", "http://localhost/callback")]
    [InlineData("http://localhostevil.com/callback", "http://localhost/callback")]
    [InlineData("http://evil.localhost:123/callback", "http://localhost/callback")]
    // Path and query must match exactly.
    [InlineData("http://localhost:123/other", "http://localhost/callback")]
    [InlineData("http://localhost:123/callback/", "http://localhost/callback")]
    [InlineData("http://localhost:123/Callback", "http://localhost/callback")]
    [InlineData("http://localhost:123/callback?a=1", "http://localhost/callback")]
    [InlineData("http://localhost:123/./callback", "http://localhost/callback")]
    // Only 127.0.0.1, localhost and [::1], each matching only itself.
    [InlineData("http://127.0.0.2:5/callback", "http://127.0.0.1/callback")]
    [InlineData("http://127.0.0.2:5/callback", "http://127.0.0.2/callback")]
    [InlineData("http://127.1:5/callback", "http://127.0.0.1/callback")]
    [InlineData("http://127.0.0.1:5/callback", "http://localhost/callback")]
    [InlineData("http://[::1]:5/callback", "http://localhost/callback")]
    [InlineData("http://[0:0:0:0:0:0:0:1]:5/callback", "http://[::1]/callback")]
    [InlineData("http://LOCALHOST:5/callback", "http://localhost/callback")]
    // A non-loopback http URI stays exact.
    [InlineData("http://example.com:5/callback", "http://example.com/callback")]
    // User info is never a loopback URI.
    [InlineData("http://user@localhost:5/callback", "http://localhost/callback")]
    [InlineData("http://localhost:5@evil.com/callback", "http://localhost/callback")]
    [InlineData("http://user:pass@localhost/callback", "http://localhost/callback")]
    // The port must be 1 to 65535 in digits, without a leading zero.
    [InlineData("http://localhost:/callback", "http://localhost/callback")]
    [InlineData("http://localhost:0/callback", "http://localhost/callback")]
    [InlineData("http://localhost:65536/callback", "http://localhost/callback")]
    [InlineData("http://localhost:+80/callback", "http://localhost/callback")]
    [InlineData("http://localhost:0x50/callback", "http://localhost/callback")]
    [InlineData("http://localhost:08080/callback", "http://localhost/callback")]
    [InlineData("http://localhost:00001/callback", "http://localhost/callback")]
    [InlineData("http://localhost/callback", "http://localhost:08080/callback")]
    // No fragment.
    [InlineData("http://localhost:5/callback#x", "http://localhost/callback#x")]
    public void Refuses(string requested, string allowed)
    {
        Assert.False(McpRedirectUris.Matches(requested, allowed));
    }
}
