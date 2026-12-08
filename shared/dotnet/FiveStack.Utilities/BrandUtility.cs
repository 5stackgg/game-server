namespace FiveStack.Utilities;

// BRAND_NAME is the panel's Branding name, set by the api when one is saved.
public static class BrandUtility
{
    public const string DefaultName = "5Stack";
    public const string DefaultHostname = "5Stack.gg";
    public const string DefaultWebsite = "https://5stack.gg";
    private const int MaxLength = 64;

    public static string? FromEnvironment() => Environment.GetEnvironmentVariable("BRAND_NAME");

    public static string Name(string? brandName) => Clean(brandName) ?? DefaultName;

    public static string Hostname(string? brandName) => Clean(brandName) ?? DefaultHostname;

    // The panel's website: WEB_DOMAIN, else the api's host without "api.".
    public static string Website(string? webUrl, string? apiUrl)
    {
        if (
            Uri.TryCreate(webUrl, UriKind.Absolute, out Uri? web)
            && (web.Scheme == Uri.UriSchemeHttps || web.Scheme == Uri.UriSchemeHttp)
            && web.IdnHost.Length > 0
        )
        {
            return web.GetLeftPart(UriPartial.Authority);
        }

        if (
            Uri.TryCreate(apiUrl, UriKind.Absolute, out Uri? api)
            && api.Scheme == Uri.UriSchemeHttps
            && api.IdnHost.StartsWith("api.", StringComparison.OrdinalIgnoreCase)
            && api.IdnHost.Length > 4
        )
        {
            string port = api.IsDefaultPort ? "" : $":{api.Port}";
            return $"https://{api.IdnHost[4..]}{port}";
        }

        return DefaultWebsite;
    }

    public static string LoginHost(string? webUrl, string? apiUrl)
    {
        Uri site = new(Website(webUrl, apiUrl));
        return site.IsDefaultPort ? site.IdnHost : $"{site.IdnHost}:{site.Port}";
    }

    // The name lands in a convar and in chat: one line, no quotes or semicolons.
    private static string? Clean(string? value)
    {
        char[] kept = (value ?? "")
            .Select(c => char.IsControl(c) ? ' ' : c)
            .Where(c => c != '"' && c != ';')
            .ToArray();
        string name = string.Join(
            ' ',
            new string(kept).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        );

        if (name.Length > MaxLength)
        {
            int length = char.IsHighSurrogate(name[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
            name = name[..length].TrimEnd();
        }

        return name.Length == 0 ? null : name;
    }
}
