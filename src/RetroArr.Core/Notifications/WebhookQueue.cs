using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RetroArr.Core.Games;

namespace RetroArr.Core.Notifications
{
    // Sends webhooks behind the caller's back: a slow endpoint must not hold up an import or a request.
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    public class WebhookQueue : BackgroundService
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(Logging.AppLoggerService.General);
        private readonly IServiceScopeFactory _scopes;
        // Bounded, so an endpoint that never answers can't fill the memory
        private readonly Channel<(WebhookEvents Event, object Data)> _events =
            Channel.CreateBounded<(WebhookEvents, object)>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropWrite });

        public WebhookQueue(IServiceScopeFactory scopes) => _scopes = scopes;

        public void Post(WebhookEvents eventType, object data) => _events.Writer.TryWrite((eventType, data));

        public void PostGame(WebhookEvents eventType, Game game) =>
            Post(eventType, new { gameId = game.Id, title = game.Title, platformId = game.PlatformId });

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var (eventType, data) in _events.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IWebhookService>().TriggerAsync(eventType, data).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error($"[Webhook] {eventType} not sent: {ex.Message}");
                }
            }
        }
    }
}
