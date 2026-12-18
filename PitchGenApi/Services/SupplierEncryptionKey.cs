namespace PitchGenApi.Services;

public static class SupplierEncryptionKey
{
    public static byte[] Read(IConfiguration configuration)
    {
        const string name = "SUPPLIER_CREDENTIALS_KEY";
        var raw = configuration[name];

        // Visual Studio may have started before the user-level variable was set.
        // Its child API process then inherits a stale environment snapshot.
        if (string.IsNullOrWhiteSpace(raw) && OperatingSystem.IsWindows())
            raw = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);

        try
        {
            var key = Convert.FromBase64String(raw ?? "");
            if (key.Length == 32) return key;
        }
        catch (FormatException) { }

        throw new InvalidOperationException("SUPPLIER_CREDENTIALS_KEY must be a base64 encoded 32-byte key.");
    }
}
