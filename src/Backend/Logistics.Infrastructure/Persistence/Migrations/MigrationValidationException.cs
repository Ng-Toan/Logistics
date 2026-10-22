namespace Logistics.Infrastructure.Persistence.Migrations;

public sealed class MigrationValidationException(string message) : InvalidOperationException(message);
