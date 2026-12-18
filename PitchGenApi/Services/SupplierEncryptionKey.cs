using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;

namespace PitchGenApi.Services;

public static class SupplierEncryptionKey
{
    public static async Task<byte[]> ReadAsync(AppDbContext db, IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        // SQL Server protects the shared key with its own encryption hierarchy.
        // Both local and hosted instances read the same key for existing credentials.
        try
        {
            var values = await db.Database.SqlQueryRaw<string>("EXEC dbo.GetSupplierCredentialsKey")
                .ToListAsync(cancellationToken);
            if (values.Count == 1)
            {
                var key = Convert.FromBase64String(values[0]);
                if (key.Length == 32) return key;
            }
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 2812 || ex.Number == 208)
        {
            // Allows local development before the shared key has been provisioned.
            return Read(configuration);
        }

        throw new InvalidOperationException("The shared supplier encryption key is unavailable.");
    }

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
