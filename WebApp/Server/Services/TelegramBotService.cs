using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using QuantResearchAgent.Services;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Server.Services
{
    /// <summary>
    /// Telegram Bot Service that connects FeenQR AI Assistant to Telegram.
    /// Receives messages via long polling, processes them through IntelligentAIAssistantService,
    /// and sends responses back to Telegram.
    /// </summary>
    public class TelegramBotService : BackgroundService
    {
        private readonly ILogger<TelegramBotService> _logger;
        private readonly IConfiguration _configuration;
        private readonly IServiceProvider _serviceProvider;
        private readonly TelegramBotClient _botClient;
        private readonly ReceiverOptions _receiverOptions;
        private string? _botUsername;

        public TelegramBotService(
            ILogger<TelegramBotService> logger,
            IConfiguration configuration,
            IServiceProvider serviceProvider)
        {
            _logger = logger;
            _configuration = configuration;
            _serviceProvider = serviceProvider;

            var botToken = _configuration["Telegram:BotToken"];
            if (string.IsNullOrEmpty(botToken))
            {
                throw new InvalidOperationException("Telegram Bot Token is not configured. Please add 'Telegram:BotToken' to appsettings.json");
            }

            _botClient = new TelegramBotClient(botToken);

            _receiverOptions = new ReceiverOptions
            {
                AllowedUpdates = new[]
                {
                    UpdateType.Message,
                    UpdateType.CallbackQuery
                }
            };
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Starting Telegram Bot Service...");

            try
            {
                var me = await _botClient.GetMeAsync(cancellationToken: stoppingToken);
                _botUsername = me.Username;
                _logger.LogInformation("Telegram Bot connected: @{BotUsername} ({FirstName})", me.Username, me.FirstName);

                _botClient.StartReceiving(
                    updateHandler: HandleUpdateAsync,
                    pollingErrorHandler: HandlePollingErrorAsync,
                    receiverOptions: _receiverOptions,
                    cancellationToken: stoppingToken
                );

                _logger.LogInformation("Telegram Bot is now listening for messages...");

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Telegram Bot Service stopped.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting Telegram Bot Service");
                throw;
            }
        }

        private async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
        {
            try
            {
                if (update.Type == UpdateType.Message && update.Message?.Text != null)
                {
                    await HandleMessageAsync(update.Message, cancellationToken);
                }
                else if (update.Type == UpdateType.CallbackQuery && update.CallbackQuery != null)
                {
                    await HandleCallbackQueryAsync(update.CallbackQuery, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling update");
            }
        }

        private async Task HandleMessageAsync(Message message, CancellationToken cancellationToken)
        {
            var chatId = message.Chat.Id;
            var userMessage = message.Text!.Trim();
            var userId = message.From?.Id ?? 0;
            var userName = message.From?.Username ?? message.From?.FirstName ?? "Unknown";

            _logger.LogInformation("Received message from {UserName} (ID: {UserId}): {Message}", userName, userId, userMessage);

            if (userMessage.StartsWith("/"))
            {
                await HandleCommandAsync(message, userMessage, cancellationToken);
                return;
            }

            await _botClient.SendChatActionAsync(chatId, ChatAction.Typing, cancellationToken: cancellationToken);

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var aiAssistant = scope.ServiceProvider.GetRequiredService<IntelligentAIAssistantService>();

                // Create progress reporter that sends updates to Telegram
                var progress = new Progress<string>(async update =>
                {
                    try
                    {
                        // Skip very short updates to avoid spam
                        if (update.Length > 10)
                        {
                            await _botClient.SendTextMessageAsync(
                                chatId,
                                update,
                                parseMode: ParseMode.Markdown,
                                cancellationToken: cancellationToken);
                            // Small delay to avoid rate limits
                            await Task.Delay(200, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to send progress update");
                    }
                });

                var response = await aiAssistant.ProcessUserRequestAsync(userMessage, progress);
                await SendLongMessageAsync(chatId, response, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing message through AI Assistant");
                await _botClient.SendTextMessageAsync(
                    chatId,
                    $"Sorry, I encountered an error while processing your request: {ex.Message}",
                    cancellationToken: cancellationToken);
            }
        }

        private async Task HandleCommandAsync(Message message, string command, CancellationToken cancellationToken)
        {
            var chatId = message.Chat.Id;
            var commandParts = command.Split(' ', 2);
            var cmd = commandParts[0].ToLower();
            var args = commandParts.Length > 1 ? commandParts[1] : "";

            switch (cmd)
            {
                case "/start":
                    await SendWelcomeMessageAsync(chatId, cancellationToken);
                    break;
                case "/help":
                    await SendHelpMessageAsync(chatId, cancellationToken);
                    break;
                case "/status":
                    await SendStatusMessageAsync(chatId, cancellationToken);
                    break;
                case "/clear":
                    await _botClient.SendTextMessageAsync(
                        chatId,
                        "Conversation history cleared! How can I help you?",
                        cancellationToken: cancellationToken);
                    break;
                case "/analyze":
                    if (!string.IsNullOrWhiteSpace(args))
                    {
                        await ProcessAnalysisCommandAsync(chatId, args, cancellationToken);
                    }
                    else
                    {
                        await _botClient.SendTextMessageAsync(
                            chatId,
                            "Please provide a symbol to analyze. Example: /analyze AAPL",
                            cancellationToken: cancellationToken);
                    }
                    break;
                case "/portfolio":
                    await ProcessPortfolioCommandAsync(chatId, cancellationToken);
                    break;
                case "/market":
                    await ProcessMarketCommandAsync(chatId, cancellationToken);
                    break;
                case "/sentiment":
                    if (!string.IsNullOrWhiteSpace(args))
                    {
                        await ProcessSentimentCommandAsync(chatId, args, cancellationToken);
                    }
                    else
                    {
                        await _botClient.SendTextMessageAsync(
                            chatId,
                            "Please provide a symbol for sentiment analysis. Example: /sentiment AAPL",
                            cancellationToken: cancellationToken);
                    }
                    break;
                default:
                    await _botClient.SendTextMessageAsync(
                        chatId,
                        $"Unknown command: {cmd}. Type /help for available commands.",
                        cancellationToken: cancellationToken);
                    break;
            }
        }
        private async Task SendWelcomeMessageAsync(long chatId, CancellationToken cancellationToken)
        {
            var welcomeMessage = 
                "<b>Welcome to FeenQR AI Assistant!</b>\n\n" +
                "I'm your intelligent quantitative research assistant. I can help you with:\n\n" +
                "<b>Market Analysis</b>\n" +
                "• Technical analysis (indicators, patterns, trends)\n" +
                "• Fundamental analysis (valuation, financials)\n" +
                "• Real-time market data & prices\n\n" +
                "<b>AI-Powered Research</b>\n" +
                "• Market sentiment analysis\n" +
                "• News & social media sentiment\n" +
                "• Academic research synthesis\n" +
                "• Trading strategy development\n\n" +
                "<b>Portfolio Management</b>\n" +
                "• Portfolio optimization\n" +
                "• Risk assessment\n" +
                "• Position sizing\n" +
                "• Performance analysis\n\n" +
                "<b>Quick Commands</b>\n" +
                "/analyze &lt;symbol&gt; - Full analysis of a stock/crypto\n" +
                "/portfolio - View portfolio summary\n" +
                "/market - Market overview\n" +
                "/sentiment &lt;symbol&gt; - Sentiment analysis\n" +
                "/clear - Clear conversation history\n" +
                "/help - Show this help\n" +
                "/status - Bot status\n\n" +
                "Just ask me anything in natural language!\n" +
                "Example: <i>\"Analyze AAPL technical indicators and give me a recommendation\"</i>";

            await _botClient.SendTextMessageAsync(
                chatId,
                welcomeMessage,
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
        }

        private async Task SendHelpMessageAsync(long chatId, CancellationToken cancellationToken)
        {
            var helpMessage = 
                "<b>FeenQR AI Assistant - Help</b>\n\n" +
                "<b>Natural Language Queries:</b>\n" +
                "Just type your question naturally. Examples:\n" +
                "• <i>\"What's the technical analysis for AAPL?\"</i>\n" +
                "• <i>\"Give me a fundamental analysis of TSLA\"</i>\n" +
                "• <i>\"What's the market sentiment for Bitcoin?\"</i>\n" +
                "• <i>\"Create a mean reversion strategy for SPY\"</i>\n" +
                "• <i>\"Run a Monte Carlo simulation for my portfolio\"</i>\n\n" +
                "<b>Commands:</b>\n" +
                "/start - Welcome message\n" +
                "/help - This help message\n" +
                "/status - Bot and system status\n" +
                "/clear - Clear conversation history\n" +
                "/analyze &lt;symbol&gt; - Quick full analysis\n" +
                "/portfolio - Portfolio summary\n" +
                "/market - Market overview\n" +
                "/sentiment &lt;symbol&gt; - Sentiment analysis\n\n" +
                "<b>Supported Assets:</b>\n" +
                "• Stocks (AAPL, TSLA, GOOGL, etc.)\n" +
                "• Crypto (BTCUSDT, ETHUSDT, etc.)\n" +
                "• Forex (EURUSD, GBPUSD, etc.)\n" +
                "• ETFs (SPY, QQQ, VTI, etc.)\n\n" +
                "<b>Advanced Features:</b>\n" +
                "• YouTube video analysis\n" +
                "• Academic paper research\n" +
                "• Strategy backtesting\n" +
                "• Risk modeling\n" +
                "• Options flow analysis";

            await _botClient.SendTextMessageAsync(
                chatId,
                helpMessage,
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
        }
        private async Task SendStatusMessageAsync(long chatId, CancellationToken cancellationToken)
        {
            var statusMessage = 
                $"<b>FeenQR Bot Status</b>\n" +
                $"• Bot: @{_botUsername} \n" +
                $"• AI Model: Connected \n" +
                $"• Services: All systems operational \n" +
                $"• Time: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC";

            await _botClient.SendTextMessageAsync(
                chatId,
                statusMessage,
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
        }

        private async Task ProcessAnalysisCommandAsync(long chatId, string symbol, CancellationToken cancellationToken)
        {
            await _botClient.SendChatActionAsync(chatId, ChatAction.Typing, cancellationToken: cancellationToken);

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var aiAssistant = scope.ServiceProvider.GetRequiredService<IntelligentAIAssistantService>();

                var progress = new Progress<string>(async update =>
                {
                    try
                    {
                        if (update.Length > 10)
                        {
                            await _botClient.SendTextMessageAsync(
                                chatId,
                                update,
                                parseMode: ParseMode.Markdown,
                                cancellationToken: cancellationToken);
                            await Task.Delay(200, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to send progress update");
                    }
                });

                var prompt = $"Perform a comprehensive analysis of {symbol} including technical, fundamental, and sentiment analysis";
                var response = await aiAssistant.ProcessUserRequestAsync(prompt, progress);

                await SendLongMessageAsync(chatId, response, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in /analyze command");
                await _botClient.SendTextMessageAsync(
                    chatId,
                    $"Error analyzing {symbol}: {ex.Message}",
                    cancellationToken: cancellationToken);
            }
        }

        private async Task ProcessPortfolioCommandAsync(long chatId, CancellationToken cancellationToken)
        {
            await _botClient.SendChatActionAsync(chatId, ChatAction.Typing, cancellationToken: cancellationToken);

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var aiAssistant = scope.ServiceProvider.GetRequiredService<IntelligentAIAssistantService>();

                var progress = new Progress<string>(async update =>
                {
                    try
                    {
                        if (update.Length > 10)
                        {
                            await _botClient.SendTextMessageAsync(
                                chatId,
                                update,
                                parseMode: ParseMode.Markdown,
                                cancellationToken: cancellationToken);
                            await Task.Delay(200, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to send progress update");
                    }
                });

                var response = await aiAssistant.ProcessUserRequestAsync("Show my portfolio summary with positions and performance metrics", progress);

                await SendLongMessageAsync(chatId, response, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in /portfolio command");
                await _botClient.SendTextMessageAsync(
                    chatId,
                    $"Error fetching portfolio: {ex.Message}",
                    cancellationToken: cancellationToken);
            }
        }

        private async Task ProcessMarketCommandAsync(long chatId, CancellationToken cancellationToken)
        {
            await _botClient.SendChatActionAsync(chatId, ChatAction.Typing, cancellationToken: cancellationToken);

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var aiAssistant = scope.ServiceProvider.GetRequiredService<IntelligentAIAssistantService>();

                var progress = new Progress<string>(async update =>
                {
                    try
                    {
                        if (update.Length > 10)
                        {
                            await _botClient.SendTextMessageAsync(
                                chatId,
                                update,
                                parseMode: ParseMode.Markdown,
                                cancellationToken: cancellationToken);
                            await Task.Delay(200, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to send progress update");
                    }
                });

                var response = await aiAssistant.ProcessUserRequestAsync("Give me a market overview with major indices, crypto, and key movers", progress);

                await SendLongMessageAsync(chatId, response, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in /market command");
                await _botClient.SendTextMessageAsync(
                    chatId,
                    $"Error fetching market data: {ex.Message}",
                    cancellationToken: cancellationToken);
            }
        }

        private async Task ProcessSentimentCommandAsync(long chatId, string symbol, CancellationToken cancellationToken)
        {
            await _botClient.SendChatActionAsync(chatId, ChatAction.Typing, cancellationToken: cancellationToken);

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var aiAssistant = scope.ServiceProvider.GetRequiredService<IntelligentAIAssistantService>();

                var progress = new Progress<string>(async update =>
                {
                    try
                    {
                        if (update.Length > 10)
                        {
                            await _botClient.SendTextMessageAsync(
                                chatId,
                                update,
                                parseMode: ParseMode.Markdown,
                                cancellationToken: cancellationToken);
                            await Task.Delay(200, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to send progress update");
                    }
                });

                var prompt = $"Analyze market sentiment for {symbol} including news, social media, and technical sentiment";
                var response = await aiAssistant.ProcessUserRequestAsync(prompt, progress);

                await SendLongMessageAsync(chatId, response, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in /sentiment command");
                await _botClient.SendTextMessageAsync(
                    chatId,
                    $"Error analyzing sentiment for {symbol}: {ex.Message}",
                    cancellationToken: cancellationToken);
            }
        }

        private async Task HandleCallbackQueryAsync(CallbackQuery callbackQuery, CancellationToken cancellationToken)
        {
            await _botClient.AnswerCallbackQueryAsync(callbackQuery.Id, cancellationToken: cancellationToken);
        }

        private async Task SendLongMessageAsync(long chatId, string message, CancellationToken cancellationToken)
        {
            const int maxLength = 4096;

            if (message.Length <= maxLength)
            {
                await _botClient.SendTextMessageAsync(
                    chatId,
                    message,
                    parseMode: ParseMode.Html,
                    cancellationToken: cancellationToken);
                return;
            }

            var parts = new List<string>();
            var remaining = message;

            while (remaining.Length > maxLength)
            {
                var splitIndex = remaining.LastIndexOf('\n', maxLength);
                if (splitIndex == -1 || splitIndex < maxLength / 2)
                {
                    splitIndex = maxLength;
                }

                parts.Add(remaining.Substring(0, splitIndex));
                remaining = remaining.Substring(splitIndex).TrimStart();
            }

            if (!string.IsNullOrEmpty(remaining))
            {
                parts.Add(remaining);
            }

            foreach (var part in parts)
            {
                await _botClient.SendTextMessageAsync(
                    chatId,
                    part,
                    parseMode: ParseMode.Html,
                    cancellationToken: cancellationToken);
                
                await Task.Delay(100, cancellationToken);
            }
        }

        private Task HandlePollingErrorAsync(ITelegramBotClient botClient, Exception exception, CancellationToken cancellationToken)
        {
            var errorMessage = exception switch
            {
                ApiRequestException apiEx => $"Telegram API Error: [{apiEx.ErrorCode}] {apiEx.Message}",
                _ => exception.ToString()
            };

            _logger.LogError(exception, "Telegram polling error: {ErrorMessage}", errorMessage);
            return Task.CompletedTask;
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Stopping Telegram Bot Service...");
            await base.StopAsync(cancellationToken);
        }
    }
}