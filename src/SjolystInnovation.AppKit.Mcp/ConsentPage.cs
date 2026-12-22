using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>
/// The server-rendered sign-in, consent and message pages. Every value is HTML-encoded, and the pages have no
/// script. <see cref="McpPageResult"/> sends them with a strict Content-Security-Policy.
/// </summary>
internal static class McpPages
{
    // Encodes &, <, >, " and ' but keeps letters such as å readable in the source.
    private static readonly HtmlEncoder s_encoder = HtmlEncoder.Create(UnicodeRanges.All);

    private static string E(string? value) => s_encoder.Encode(value ?? "");

    public static McpPageResult Login(
        McpTexts texts, string siteName, string action, string returnUrl, IReadOnlyList<McpProviderLink> providers,
        AntiforgeryTokenSet? tokens, string? email = null, string? error = null)
    {
        var body = new StringBuilder();
        body.Append("<h1>").Append(E(texts[McpTexts.LoginTitle])).Append("</h1>")
            .Append("<p class=\"muted\">").Append(E(texts[McpTexts.LoginIntro])).Append("</p>");
        if (error is not null)
        {
            body.Append("<p class=\"error\" role=\"alert\">").Append(E(error)).Append("</p>");
        }

        // One link per provider, above the password form when both show.
        if (providers.Count > 0)
        {
            body.Append("<div class=\"providers\">");
            foreach (var provider in providers)
            {
                body.Append("<a class=\"button primary\" href=\"").Append(E(provider.Href)).Append("\">")
                    .Append(E(provider.Text)).Append("</a>");
            }

            body.Append("</div>");
        }

        // Without password sign-in there are no tokens and no form.
        if (tokens is null)
        {
            return new McpPageResult(StatusCodes.Status200OK, Document(texts, siteName, texts[McpTexts.LoginTitle], body));
        }

        body.Append("<form method=\"post\" action=\"").Append(E(action)).Append("\">");
        Hidden(body, tokens.FormFieldName, tokens.RequestToken);
        Hidden(body, "ReturnUrl", returnUrl);
        body.Append("<label for=\"email\">").Append(E(texts[McpTexts.LoginEmail])).Append("</label>")
            .Append("<input id=\"email\" name=\"Email\" type=\"email\" autocomplete=\"username\" required autofocus value=\"")
            .Append(E(email)).Append("\">")
            .Append("<label for=\"password\">").Append(E(texts[McpTexts.LoginPassword])).Append("</label>")
            .Append("<input id=\"password\" name=\"Password\" type=\"password\" autocomplete=\"current-password\" required>")
            .Append("<button type=\"submit\" class=\"primary\">").Append(E(texts[McpTexts.LoginButton])).Append("</button>")
            .Append("</form>");
        return new McpPageResult(StatusCodes.Status200OK, Document(texts, siteName, texts[McpTexts.LoginTitle], body));
    }

    public static McpPageResult Consent(
        McpTexts texts, string siteName, string action, string clientName, string redirectHost, bool canWrite,
        IEnumerable<KeyValuePair<string, string?>> fields, AntiforgeryTokenSet tokens, string? redirectOrigin)
    {
        var title = texts.Fill(McpTexts.ConsentTitle, ("client", clientName), ("site", siteName));
        var body = new StringBuilder();
        body.Append("<h1>").Append(E(title)).Append("</h1>")
            .Append("<p>").Append(E(texts.Fill(canWrite ? McpTexts.ConsentBody : McpTexts.ConsentBodyReadOnly, ("client", clientName)))).Append("</p>")
            .Append("<p class=\"muted\">").Append(E(texts.Fill(McpTexts.ConsentRedirect, ("host", redirectHost)))).Append("</p>")
            .Append("<form method=\"post\" action=\"").Append(E(action)).Append("\">");
        Hidden(body, tokens.FormFieldName, tokens.RequestToken);
        foreach (var field in fields)
        {
            Hidden(body, field.Key, field.Value);
        }

        body.Append("<div class=\"buttons\">")
            .Append("<button type=\"submit\" name=\"decision\" value=\"allow\" class=\"primary\">")
            .Append(E(texts[McpTexts.ConsentAllow])).Append("</button>")
            .Append("<button type=\"submit\" name=\"decision\" value=\"deny\">")
            .Append(E(texts[McpTexts.ConsentCancel])).Append("</button>")
            .Append("</div></form>");
        return new McpPageResult(StatusCodes.Status200OK, Document(texts, siteName, title, body), redirectOrigin);
    }

    public static McpPageResult Message(McpTexts texts, string siteName, int status, string titleKey, string textKey)
    {
        var body = new StringBuilder()
            .Append("<h1>").Append(E(texts[titleKey])).Append("</h1>")
            .Append("<p>").Append(E(texts[textKey])).Append("</p>");
        return new McpPageResult(status, Document(texts, siteName, texts[titleKey], body));
    }

    public static McpPageResult BadRequest(McpTexts texts, string siteName) =>
        Message(texts, siteName, StatusCodes.Status400BadRequest, McpTexts.BadRequestTitle, McpTexts.BadRequest);

    public static McpPageResult NotAllowed(McpTexts texts, string siteName) =>
        Message(texts, siteName, StatusCodes.Status403Forbidden, McpTexts.NotAllowedTitle, McpTexts.NotAllowed);

    public static McpPageResult TwoFactorNotSupported(McpTexts texts, string siteName) =>
        Message(texts, siteName, StatusCodes.Status403Forbidden, McpTexts.NotAllowedTitle, McpTexts.TwoFactorNotSupported);

    private static void Hidden(StringBuilder html, string name, string? value) =>
        html.Append("<input type=\"hidden\" name=\"").Append(E(name)).Append("\" value=\"").Append(E(value)).Append("\">");

    private static string Document(McpTexts texts, string siteName, string title, StringBuilder body) =>
        new StringBuilder()
            .Append("<!doctype html><html lang=\"").Append(E(texts.Language)).Append("\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<meta name=\"robots\" content=\"noindex, nofollow\">")
            .Append("<title>").Append(E(title)).Append("</title><style>").Append(Style).Append("</style></head>")
            .Append("<body><main><p class=\"site\">").Append(E(siteName)).Append("</p>")
            .Append(body)
            .Append("</main></body></html>")
            .ToString();

    private const string Style =
        ":root{color-scheme:light dark;--bg:#f4f5f7;--card:#fff;--text:#1a1c20;--muted:#5d636e;--line:#d5d9e0;"
        + "--accent:#1f4fd1;--accent-text:#fff;--error-bg:#fdecec;--error:#a1231b}"
        + "@media (prefers-color-scheme:dark){:root{--bg:#121417;--card:#1c1f24;--text:#eceef2;--muted:#a3a9b4;"
        + "--line:#363b44;--accent:#7c9cff;--accent-text:#0d1117;--error-bg:#3a1d1c;--error:#ffb4ab}}"
        + "*{box-sizing:border-box}"
        + "body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;padding:16px;"
        + "background:var(--bg);color:var(--text);font:16px/1.5 system-ui,-apple-system,\"Segoe UI\",Roboto,sans-serif}"
        + "main{width:100%;max-width:26rem;background:var(--card);border:1px solid var(--line);border-radius:12px;padding:28px 24px}"
        + ".site{margin:0 0 8px;color:var(--muted);font-size:.875rem;font-weight:600;letter-spacing:.02em}"
        + "h1{margin:0 0 16px;font-size:1.375rem;line-height:1.3;overflow-wrap:anywhere}"
        + "p{margin:0 0 16px;overflow-wrap:anywhere}.muted{color:var(--muted);font-size:.9375rem}"
        + ".error{background:var(--error-bg);color:var(--error);border-radius:8px;padding:10px 12px}"
        + "label{display:block;margin:0 0 4px;font-weight:600;font-size:.9375rem}"
        + "input{display:block;width:100%;margin:0 0 16px;padding:10px 12px;font:inherit;color:inherit;"
        + "background:var(--card);border:1px solid var(--line);border-radius:8px}"
        + "input:focus,button:focus-visible{outline:2px solid var(--accent);outline-offset:2px}"
        + "button,.button{width:100%;min-height:44px;padding:10px 16px;font:inherit;font-weight:600;cursor:pointer;"
        + "color:var(--text);background:transparent;border:1px solid var(--line);border-radius:8px}"
        + ".button{display:flex;align-items:center;justify-content:center;text-decoration:none}"
        + ".button:focus-visible{outline:2px solid var(--accent);outline-offset:2px}"
        + ".primary{color:var(--accent-text);background:var(--accent);border-color:var(--accent)}"
        + ".providers{display:flex;flex-direction:column;gap:12px;margin:0 0 24px}"
        + ".buttons{display:flex;flex-wrap:wrap-reverse;gap:12px;margin-top:8px}.buttons button{flex:1 1 10rem}";
}

/// <summary>
/// Sends a page with a Content-Security-Policy that allows no script, no framing and forms that post only to this
/// site, and with headers that keep the page out of caches and keep its URL out of the Referer header.
/// </summary>
internal sealed class McpPageResult(int status, string html, string? formActionOrigin = null) : IResult
{
    public int Status => status;

    public string Html => html;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";

        // Browsers also check form-action against the redirect that follows a form post. The consent form's answer
        // redirects to the client, so its origin is allowed on that page.
        var formAction = formActionOrigin is null ? "'self'" : "'self' " + formActionOrigin;
        var headers = response.Headers;
        headers.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'unsafe-inline'; form-action {formAction}; frame-ancestors 'none'; base-uri 'none'";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
        headers.Pragma = "no-cache";
        return response.WriteAsync(html, Encoding.UTF8, httpContext.RequestAborted);
    }
}
