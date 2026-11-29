namespace Agentweaver.Identity.Broker;

internal sealed class ModelProviderRemovalWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<ModelProviderRemovalWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var client = scope.ServiceProvider.GetRequiredService<BrokerModelProviderRemovalClient>();
                var settlement = scope.ServiceProvider.GetRequiredService<ModelProviderRemovalSettlementService>();
                Guid? after = null;
                do
                {
                    var page = await client.PullAsync(after, stoppingToken).ConfigureAwait(false);
                    foreach (var intent in page.Removals)
                    {
                        try
                        {
                            await settlement.SettleAsync(intent, stoppingToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            logger.LogWarning(
                                exception,
                                "Provider removal {OperationId} remains pending; code={Code}",
                                intent.OperationId,
                                "provider_removal_settlement_retry");
                        }
                    }
                    after = page.NextAfterOperationId;
                }
                while (after is not null);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Provider removal settlement is pending; code={Code}",
                    "provider_removal_settlement_retry");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
        }
    }
}
