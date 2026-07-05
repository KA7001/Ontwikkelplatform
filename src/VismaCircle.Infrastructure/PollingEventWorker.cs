using Microsoft.Extensions.Hosting;
using VismaCircle.Contracts;

namespace VismaCircle.Infrastructure;

public abstract class PollingEventWorker : BackgroundService
{
    protected SqliteDatabase Database { get; }
    private readonly TimeSpan _pollInterval;

    protected PollingEventWorker(SqliteDatabase database, TimeSpan? pollInterval = null)
    {
        Database = database;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
    }

    protected abstract string ServiceName { get; }
    protected abstract IReadOnlyCollection<string> SubscribedEventTypes { get; }
    protected abstract Task HandleEventAsync(EventEnvelope eventEnvelope, CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var pendingEvents = Database.FetchPendingEvents(ServiceName, SubscribedEventTypes, limit: 20);
            if (pendingEvents.Count == 0)
            {
                await Task.Delay(_pollInterval, stoppingToken).ConfigureAwait(false);
                continue;
            }

            foreach (var eventEnvelope in pendingEvents)
            {
                try
                {
                    await HandleEventAsync(eventEnvelope, stoppingToken).ConfigureAwait(false);
                    Database.MarkDelivered(ServiceName, eventEnvelope.EventId);
                }
                catch (Exception exception)
                {
                    Database.MarkDelivered(ServiceName, eventEnvelope.EventId, "failed", exception.Message);
                    Database.InsertAudit(ServiceName, "event_failed", eventEnvelope.WorkflowId, eventEnvelope.EventId, new
                    {
                        eventEnvelope.EventType,
                        exception.Message
                    });
                }
            }
        }
    }
}
