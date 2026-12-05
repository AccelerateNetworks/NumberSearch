using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

using Models;

using System.Runtime.InteropServices;
using System.Text.Json;

namespace Messaging
{
    public class TimedHostedService(ILogger<TimedHostedService> logger, AppSettings appSettings) : BackgroundService
    {
        private readonly ILogger<TimedHostedService> _logger = logger;
        private int _executionCount;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("[Background Worker] Timed Hosted Service running.");

            // When the timer should have no due-time, then do the work once now.
            await DoWork(appSettings, stoppingToken);

            // Most email clients refresh every 10 seconds per a brief googling.
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(10));

            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    await DoWork(appSettings, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("[Background Worker] Timed Hosted Service is stopping.");
            }
        }

        // Could also be a async method, that can be awaited in ExecuteAsync above
        private async Task DoWork(AppSettings appSettings, CancellationToken cls)
        {
            int count = Interlocked.Increment(ref _executionCount);

            _logger.LogInformation("[Background Worker] Timed Hosted Service is running.");

            var contextOptions = new DbContextOptionsBuilder<MessagingContext>()
                                .UseSqlite()
                                .Options;
            using var dbContext = new MessagingContext(contextOptions);

            try
            {
                // Check for emails
                var emails = await InboundEmailParser.FetchAsync(appSettings.TextsMail, appSettings.ConnectionStrings.EmailUsername, appSettings.ConnectionStrings.EmailPassword, cls);
                // Transform each email to a text message
                foreach (var email in MemoryMarshal.ToEnumerable(emails))
                {
                    if (!await SenderAllowedAsync(email, dbContext))
                    {
                        continue;
                    }
                    await EmailToForwardedMessageAsync(email, dbContext);
                    _logger.LogInformation("[Background Worker] [EmailToText] Forwarded message To {to} From {from}", email.To, email.From);
                }
            }
            catch (Exception ex) 
            {

                _logger.LogInformation("[Background Worker] [EmailToText] Failed to get new email messages. {ex}", ex);
            }

            // Send the messages outbound
            _logger.LogInformation("[Background Worker] Timed Hosted Service has completed.");
        }

        /// <summary>
        /// Anyone who knows a customer's number and a texter's number can email a reply that becomes a text. When
        /// TextsMail.RequireRegisteredSender is on, only the address registered for the customer's number may do that;
        /// when off, a mismatch is logged so the setting can be turned on safely.
        /// </summary>
        private async Task<bool> SenderAllowedAsync(InboundEmail email, MessagingContext db)
        {
            var dialed = email.To.Length == 11 && email.To.StartsWith('1') ? email.To[1..] : email.To;
            var client = await db.ClientRegistrations.AsNoTracking().FirstOrDefaultAsync(x => x.AsDialed == dialed || x.AsDialed == email.To);
            bool matches = client is not null && string.Equals(client.Email.Trim(), email.SenderAddress.Trim(), StringComparison.OrdinalIgnoreCase);
            if (matches)
            {
                return true;
            }
            _logger.LogWarning("[Background Worker] [EmailToText] Reply for {To} came from {Sender}, not the registered address (RequireRegisteredSender={Require}).",
                email.To, email.SenderAddress, appSettings.TextsMail.RequireRegisteredSender);
            if (appSettings.TextsMail.RequireRegisteredSender)
            {
                TextsMailMetrics.InboundRejected.WithLabels("unregistered_sender").Inc();
                return false;
            }
            return true;
        }

        private async Task EmailToForwardedMessageAsync(InboundEmail email, MessagingContext messagingContext)
        {
            var message = new SendMessageRequest()
            {
                // Reverse from and to here, as we are responding.
                To = email.From,
                MSISDN = email.To,
                MediaURLs = [],
                Message = email.Content
            };
            _logger.LogInformation("[Background Worker] Send Message Request: {message}", System.Text.Json.JsonSerializer.Serialize(message));
            var response = await Endpoints.SendMessageAsync(message, false, appSettings, messagingContext);
            var text = System.Text.Json.JsonSerializer.Serialize(response.Result as Ok<SendMessageResponse>);

            // Get the message record and then add the incoming email info to it?!? This will make it easier to debug.
            var messageRecord = await messagingContext.Messages.Where(x => x.From == email.From && x.MessageSource == MessageSource.Outgoing).OrderByDescending(x => x.DateReceivedUTC).FirstOrDefaultAsync();
            if (messageRecord is not null && messageRecord.Id != Guid.Empty)
            {
                messageRecord.EmailMessage = JsonSerializer.Serialize(email);
                messageRecord.ForwardedToEmail = true;
                await messagingContext.SaveChangesAsync();
            }
            text = string.IsNullOrWhiteSpace(text) ? System.Text.Json.JsonSerializer.Serialize(response.Result as BadRequest<SendMessageResponse>) : text;
            _logger.LogInformation("[Background Worker] Send Message Response: {text}", text);
        }
    }
}
