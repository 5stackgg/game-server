namespace FiveStack.Utilities;

// BRAND_NAME is the panel's Branding name, set by the api when one is saved.
public static class BrandUtility
{
    public const string DefaultName = "5Stack";
    public const string DefaultHostname = "5Stack.gg";
    public const string DefaultLoginHost = "5stack.gg";
    private const int MaxLength = 64;

    public static string? FromEnvironment() => Environment.GetEnvironmentVariable("BRAND_NAME");

    public static string Name(string? brandName) => Clean(brandName) ?? DefaultName;

    public static string Hostname(string? brandName) => Clean(brandName) ?? DefaultHostname;

    // Where players are told to log in: a branded panel serves its api at api.<web host>.
    public static string LoginHost(string? brandName, string? apiUrl)
    {
        if (
            Clean(brandName) == null
            || !Uri.TryCreate(apiUrl, UriKind.Absolute, out Uri? api)
            || api.Scheme != Uri.UriSchemeHttps
            || !api.IdnHost.StartsWith("api.", StringComparison.OrdinalIgnoreCase)
            || api.IdnHost.Length <= 4
        )
        {
            return DefaultLoginHost;
        }

        string port = api.IsDefaultPort ? "" : $":{api.Port}";
        return $"{api.IdnHost[4..]}{port}";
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
