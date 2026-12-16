using System.Text.Json;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Logistics.IntegrationTests.Support;

internal static class InMemoryDbFactory
{
    public static LogisticsDbContext Create(string? databaseName = null) => new(
        new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseInMemoryDatabase(databaseName ?? "inmemory-" + Guid.NewGuid().ToString("N"))
            .ReplaceService<IModelCustomizer, JsonDocumentModelCustomizer>()
            .Options);

    internal sealed class JsonDocumentModelCustomizer(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            var converter = new ValueConverter<JsonDocument, string>(
                document => document.RootElement.GetRawText(),
                json => JsonDocument.Parse(json, default(JsonDocumentOptions)));
            foreach (var entity in modelBuilder.Model.GetEntityTypes())
                foreach (var property in entity.GetProperties().Where(p => p.ClrType == typeof(JsonDocument)))
                    property.SetValueConverter(converter);
        }
    }
}
