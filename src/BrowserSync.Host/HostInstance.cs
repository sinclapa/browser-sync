namespace BrowserSync.Host;

/// <summary>
/// Which BrowserSync this process is: the real one, or the isolated test one. Port, data
/// directory and accepted extension travel together so that a run can never be half-isolated —
/// e.g. a test browser talking to the host that owns the user's real bookmarks.
/// </summary>
public sealed record HostInstance(int Port, string DataDirectory, string ExtensionId, bool IsTest)
{
    // Extension IDs are derived by Chromium from the manifest "key", so both are fixed. The test
    // build (scripts/test-mode.ps1) has its own key, hence its own ID, and each host refuses the
    // other's extension.
    public const string RealExtensionId = "pkppgjkgfojgacpeghejnckhnipbgeld";
    public const string TestExtensionId = "llcghpkkkibpjndemngncjdplcepnacd";

    public static HostInstance Real { get; } = new(8787, LocalAppData("BrowserSync"), RealExtensionId, IsTest: false);

    public static HostInstance Test { get; } = new(18787, LocalAppData("BrowserSync-Test"), TestExtensionId, IsTest: true);

    /// <summary>Set once at startup, before anything touches <see cref="AppPaths"/>.</summary>
    public static HostInstance Current { get; set; } = Real;

    public string AllowedOrigin => $"chrome-extension://{ExtensionId}";

    /// <summary><c>--test-mode [--test-data-dir PATH]</c> selects the test instance. Any other
    /// <c>--test…</c> argument is refused: silently ignoring a typo would start the REAL host
    /// for someone who believes they are testing safely.</summary>
    public static HostInstance FromArgs(string[] args)
    {
        var isTest = false;
        string? dataDirectory = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--test-mode")
                isTest = true;
            else if (args[i] == "--test-data-dir" && i + 1 < args.Length)
                dataDirectory = Path.GetFullPath(args[++i]);
            else if (args[i].TrimStart('-').StartsWith("test", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Unrecognised or incomplete argument '{args[i]}'. Did you mean --test-mode?");
        }

        if (dataDirectory is not null && !isTest)
            throw new ArgumentException("--test-data-dir only applies together with --test-mode.");

        return !isTest ? Real : dataDirectory is null ? Test : Test with { DataDirectory = dataDirectory };
    }

    private static string LocalAppData(string folder) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), folder);
}
