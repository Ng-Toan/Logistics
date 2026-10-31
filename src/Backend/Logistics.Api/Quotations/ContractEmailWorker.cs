using Logistics.Application.Contracts;
using Logistics.Infrastructure.Contracts;
using Microsoft.Extensions.Options;
namespace Logistics.Api.Quotations;

public sealed class ContractEmailWorker(IServiceScopeFactory scopes,IOptions<ContractEmailOptions> options,ILogger<ContractEmailWorker> logger) : BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  if(!options.Value.Enabled)return;
  while(!stoppingToken.IsCancellationRequested)
  {
   try{await using var scope=scopes.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<ContractEmailProcessor>().RunOneAsync(stoppingToken);}
   catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
   catch(Exception e)when(e is not OutOfMemoryException){logger.LogWarning("Contract email cycle needs recovery ({ErrorType}); no raw payload/token logged.",e.GetType().Name);}
   try{await Task.Delay(TimeSpan.FromSeconds(Math.Max(1,options.Value.PollSeconds)),stoppingToken);}catch(OperationCanceledException){break;}
  }
 }
}
