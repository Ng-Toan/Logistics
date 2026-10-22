using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Logistics.Infrastructure.Persistence.Migrations;

public static class MigrationCommands
{
    public static int Execute(IConfiguration configuration, TextWriter output, TextWriter error)
    {
        try
        {
            var operation = configuration["database-command"] switch
            {
                "status" => MigrationOperation.Status,
                "migrate" => MigrationOperation.Migrate,
                "bootstrap" => MigrationOperation.Bootstrap,
                "verify-legacy" => MigrationOperation.VerifyLegacy,
                "adopt-legacy" => MigrationOperation.AdoptLegacy,
                _ => throw new InvalidOperationException("Use --database-command status|migrate|bootstrap|verify-legacy|adopt-legacy.")
            };
            var result = new DatabaseMigrationRunner(new MigrationCatalog()).Run(configuration, operation, output.WriteLine);
            output.WriteLine(JsonSerializer.Serialize(result));
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }
        catch
        {
            error.WriteLine("Migration command failed. Review configuration and catalog; sensitive error details suppressed.");
            return 1;
        }
    }
}
