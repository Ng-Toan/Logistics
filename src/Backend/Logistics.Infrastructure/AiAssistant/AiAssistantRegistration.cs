using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Gemini;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Infrastructure.AiAssistant;

public static class AiAssistantRegistration
{
    public static IServiceCollection AddAiAssistant(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AiAssistantOptions>(configuration.GetSection(AiAssistantOptions.Section));
        services.AddSingleton<AiTurnCapacity>();
        services.AddSingleton<IAiToolSessionFactory, LogisticsMcpSessionFactory>();
        services.AddScoped<AiChatOrchestrator>();
        services.AddScoped<IAiAssistantService, AiAssistantService>();
        services.AddHttpClient<IAiModel, GeminiModel>(client => client.Timeout = TimeSpan.FromSeconds(45))
            .RemoveAllLoggers();
        return services;
    }
}
