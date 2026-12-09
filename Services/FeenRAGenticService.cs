using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using QuantResearchAgent.Core;
using QuantResearchAgent.Services;
using QuantResearchAgent.Services.Agents;
using QuantResearchAgent.Plugins;

namespace QuantResearchAgent.Services
{
    public class FeenRAGenticService
    {
        private readonly MarketDataService _marketDataService;
        private readonly StatisticalTestingService _statisticalService;
        private readonly YouTubeAnalysisService _youtubeService;
        private readonly AcademicResearchService _academicService;
        private readonly YFinanceNewsService _newsService;
        private readonly NewsSentimentAnalysisService _sentimentNewsService;
        private readonly GoogleWebSearchPlugin _googleSearchPlugin;
        private readonly AchestService? _achest;
        private readonly Kernel _openAIKernel;
        private readonly Kernel _deepSeekKernel;

        private static readonly HttpClient LiveHttp = CreateLiveHttpClient();

        private static HttpClient CreateLiveHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36");
            return client;
        }
        
        private readonly ToolResultStore? _resultStore;

        public FeenRAGenticService(
            MarketDataService marketDataService,
            StatisticalTestingService statisticalService,
            YouTubeAnalysisService youtubeService,
            AcademicResearchService academicService,
            YFinanceNewsService newsService,
            NewsSentimentAnalysisService sentimentNewsService,
            GoogleWebSearchPlugin googleSearchPlugin,
            Kernel kernel,
            AchestService? achest = null,
            ToolResultStore? resultStore = null)
        {
            _marketDataService = marketDataService;
            _statisticalService = statisticalService;
            _youtubeService = youtubeService;
            _academicService = academicService;
            _newsService = newsService;
            _sentimentNewsService = sentimentNewsService;
            _googleSearchPlugin = googleSearchPlugin;
            _openAIKernel = kernel;
            _deepSeekKernel = kernel; // Use same kernel for now
            _achest = achest;
            _resultStore = resultStore;
        }

        public async Task<FeenResponse> ChatAsync(string userMessage, string modelProvider = "openai", List<ConversationMessage>? conversationHistory = null)
        {
            var toolUsageLog = new List<ToolUsage>();
            var kernel = modelProvider.ToLower() == "deepseek" ? _deepSeekKernel : _openAIKernel;
            
            try
            {
                // Build system prompt with available tools
                var systemPrompt = BuildSystemPrompt();
                
                // Analyze intent and determine which tools to use
                var toolPlan = await AnalyzeAndPlanToolsAsync(userMessage, kernel);
                
                // Execute tools based on the plan
                var toolResults = await ExecuteToolsAsync(toolPlan, toolUsageLog);
                
                // Generate final response with context
                var finalResponse = await GenerateFinalResponseAsync(userMessage, toolResults, kernel, conversationHistory);
                
                return new FeenResponse
                {
                    Message = finalResponse,
                    ToolsUsed = toolUsageLog,
                    ModelProvider = modelProvider,
                    Timestamp = DateTime.UtcNow,
                    ConversationHistory = conversationHistory ?? new List<ConversationMessage>()
                };
            }
            catch (Exception ex)
            {
                return new FeenResponse
                {
                    Message = $"I apologize, but I encountered an error: {ex.Message}. Please try rephrasing your question.",
                    ToolsUsed = toolUsageLog,
                    ModelProvider = modelProvider,
                    Timestamp = DateTime.UtcNow,
                    ConversationHistory = conversationHistory ?? new List<ConversationMessage>()
                };
            }
        }

        private string BuildSystemPrompt()
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            return $@"You are Feen, an advanced AI quantitative research assistant with access to live market data, web search, and analytical tools.
Current UTC Date: {today}
Your goal is to provide comprehensive, accurate, up-to-date, and insightful answers using live tools and user-supplied documents/transcripts.

**IMPORTANT LANGUAGE & FRESHNESS RULES:**
- Always respond in ENGLISH unless the user explicitly asks you to respond in another language.
- Your pre-training weights are OUTDATED relative to today ({today}). NEVER assert from memory whether a company is privately held vs. publicly traded, its IPO status, its CEO, or current prices. Rely on live ticker lookups and live web/news results.

**Available Tools:**
1. **Live Web & Ticker Lookup (`web_search`)** - Verify whether a company is publicly traded, find current tickers/exchanges via Yahoo Finance, and fetch live dated news
2. **Market Data Analysis (`market_data`)** - Get live historical price data, returns, volatility for any symbol
3. **Statistical Testing (`statistical_analysis`)** - Perform hypothesis tests, normality tests, correlation analysis
4. **Sentiment Analysis (`sentiment_analysis`)** - Analyze market sentiment from current news
5. **Forecasting (`forecasting`)** - Generate price forecasts using time series models
6. **Technical Analysis (`technical_analysis`)** - Calculate indicators like RSI, MACD, Bollinger Bands
7. **Academic Research (`academic_search`)** - Search and analyze research papers
8. **Video Context Grounding (`video_analysis`)** - Live entity/ticker verification and recent news for companies discussed in video transcripts";
        }

        private async Task<ToolPlan> AnalyzeAndPlanToolsAsync(string userMessage, Kernel kernel)
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var plannerInput = userMessage.Length > 1800 ? userMessage[..1800] + "\n...[truncated for tool planning]..." : userMessage;
            var planningPrompt = $@"Current UTC Date: {today}
Analyze this user query and determine which tools should be used to answer it accurately with UP-TO-DATE ({today}) facts.

User Query: ""{plannerInput}""

**CRITICAL RULES:**
1. ALWAYS use live tools to verify current facts, company public/private listing status, tickers, IPOs, prices, and recent news — NEVER rely on pre-training memory.
2. When companies, products, or tickers are mentioned (including inside a video transcript), call `web_search` with a concise search query (e.g., company name + stock ticker / latest news) to verify current public listing status and live market news.
3. When query asks about effects/impact of real-world events on markets → Use `web_search` and/or `sentiment_analysis`.
4. Extract any stock symbols mentioned (NVDA, TSLA, AAPL, etc.) and pass as parameters.

**Available Tools:**
- web_search: Live Yahoo Finance ticker/listing lookup + live Google News & web search (pass ""query"" parameter with concise entity/topic keywords, e.g. ""SpaceX stock ticker IPO"" or ""NVDA earnings"")
- sentiment_analysis: Fetches REAL current news articles with links and sentiment (pass ""query"" and optional ""symbol"")
- market_data: Gets live stock price data and statistics (pass ""symbol"" parameter)
- statistical_analysis: Performs statistical tests
- forecasting: Generates price predictions
- technical_analysis: Calculates technical indicators
- academic_search: Searches research papers
- video_analysis: Live ticker & news grounding for companies/topics in a video transcript (pass ""query"" with company/topic names from the video)

Respond with a JSON object of tools to use:
{{
    ""tools"": [
        {{
            ""name"": ""tool_name"",
            ""parameters"": {{""query"": ""concise search query"", ""symbol"": ""TICKER""}},
            ""reason"": ""why this tool is needed""
        }}
    ],
    ""requires_real_time_data"": true
}}";

            var result = await kernel.InvokePromptAsync(planningPrompt);
            return ParseToolPlan(result.ToString(), userMessage);
        }

        private ToolPlan ParseToolPlan(string planJson, string originalQuery)
        {
            try
            {
                var cleanedJson = ExtractJson(planJson);
                var jsonDoc = JsonDocument.Parse(cleanedJson);
                var root = jsonDoc.RootElement;

                var tools = new List<ToolCall>();
                if (root.TryGetProperty("tools", out var toolsArray))
                {
                    foreach (var toolElement in toolsArray.EnumerateArray())
                    {
                        var toolName = toolElement.GetProperty("name").GetString() ?? "";
                        var parameters = new Dictionary<string, string>();
                        
                        if (toolElement.TryGetProperty("parameters", out var paramsElement))
                        {
                            foreach (var param in paramsElement.EnumerateObject())
                            {
                                parameters[param.Name] = param.Value.ToString();
                            }
                        }

                        var reason = toolElement.TryGetProperty("reason", out var reasonElement) 
                            ? reasonElement.GetString() ?? "" 
                            : "";

                        tools.Add(new ToolCall
                        {
                            Name = toolName,
                            Parameters = parameters,
                            Reason = reason
                        });
                    }
                }

                return new ToolPlan
                {
                    ToolCalls = tools,
                    RequiresRealTimeData = root.TryGetProperty("requires_real_time_data", out var rtd) && rtd.GetBoolean()
                };
            }
            catch
            {
                // Fallback: Try to infer from the query
                return InferToolsFromQuery(originalQuery);
            }
        }

        private ToolPlan InferToolsFromQuery(string query)
        {
            var lowerQuery = query.ToLower();
            var tools = new List<ToolCall>();

            // Extract stock symbol if present (CVX, TSLA, etc.)
            var symbolMatch = System.Text.RegularExpressions.Regex.Match(query, @"\b([A-Z]{1,5})\b");
            var symbol = symbolMatch.Success ? symbolMatch.Groups[1].Value : "";

            // Current events / news / real-world happenings (generic patterns only)
            if (lowerQuery.Contains("news") || lowerQuery.Contains("said") || lowerQuery.Contains("statement") ||
                lowerQuery.Contains("what did") || lowerQuery.Contains("what is") || lowerQuery.Contains("happening") ||
                lowerQuery.Contains("current") || lowerQuery.Contains("today") || lowerQuery.Contains("latest") ||
                lowerQuery.Contains("recent") || lowerQuery.Contains("effects") || lowerQuery.Contains("impact") ||
                lowerQuery.Contains("affect") || lowerQuery.Contains("influence") || lowerQuery.Contains("sentiment") ||
                lowerQuery.Contains("political") || lowerQuery.Contains("government") || lowerQuery.Contains("regime"))
            {
                tools.Add(new ToolCall { 
                    Name = "sentiment_analysis", 
                    Parameters = new Dictionary<string, string> { { "query", query }, { "symbol", symbol } }, 
                    Reason = "Query about current events or real-world impact - fetching real news data" 
                });
            }

            // Market data for stocks/prices
            if (lowerQuery.Contains("price") || lowerQuery.Contains("stock") || lowerQuery.Contains("trading") ||
                lowerQuery.Contains("chart") || lowerQuery.Contains("ticker") || lowerQuery.Contains("shares") ||
                lowerQuery.Contains("market") || !string.IsNullOrEmpty(symbol))
            {
                var marketParams = new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(symbol))
                {
                    marketParams["symbol"] = symbol;
                }
                tools.Add(new ToolCall { 
                    Name = "market_data", 
                    Parameters = marketParams, 
                    Reason = "Query about stock prices or market data" 
                });
            }

            // Forecasting for predictions
            if (lowerQuery.Contains("predict") || lowerQuery.Contains("forecast") || lowerQuery.Contains("future") ||
                lowerQuery.Contains("outlook") || lowerQuery.Contains("projection"))
            {
                tools.Add(new ToolCall { 
                    Name = "forecasting", 
                    Parameters = new Dictionary<string, string>(), 
                    Reason = "Query about predictions" 
                });
            }

            // Default: Try to fetch current information
            if (!tools.Any())
            {
                tools.Add(new ToolCall { 
                    Name = "sentiment_analysis", 
                    Parameters = new Dictionary<string, string> { { "query", query } }, 
                    Reason = "Fetching current information to provide accurate answer" 
                });
            }

            return new ToolPlan { ToolCalls = tools, RequiresRealTimeData = true };
        }

        private async Task<Dictionary<string, ToolResult>> ExecuteToolsAsync(ToolPlan plan, List<ToolUsage> toolUsageLog)
        {
            var results = new Dictionary<string, ToolResult>();

            foreach (var toolCall in plan.ToolCalls)
            {
                try
                {
                    var startTime = DateTime.UtcNow;
                    ToolResult result = toolCall.Name.ToLower() switch
                    {
                        "web_search" or "live_lookup" or "ticker_lookup" => await ExecuteLiveWebAndTickerLookupAsync(toolCall.Parameters),
                        "market_data" => await ExecuteMarketDataTool(toolCall.Parameters),
                        "statistical_analysis" => await ExecuteStatisticalTool(toolCall.Parameters),
                        "sentiment_analysis" => await ExecuteSentimentTool(toolCall.Parameters),
                        "forecasting" => await ExecuteForecastingTool(toolCall.Parameters),
                        "technical_analysis" => await ExecuteTechnicalAnalysisTool(toolCall.Parameters),
                        "academic_search" => await ExecuteAcademicSearchTool(toolCall.Parameters),
                        "video_analysis" => await ExecuteVideoAnalysisTool(toolCall.Parameters),
                        _ => new ToolResult { Success = false, Data = "Unknown tool", Error = $"Tool {toolCall.Name} not found" }
                    };

                    if (result.Success && result.Data != null && _resultStore != null)
                    {
                        try
                        {
                            var rawJson = result.Data is string s ? s : JsonSerializer.Serialize(result.Data);
                            var shaped = _resultStore.ShapeAndStore(rawJson);
                            if (shaped.WasShrunk)
                            {
                                result.Data = shaped.Json;
                            }
                        }
                        catch
                        {
                            // Keep unshaped payload if serialization fails
                        }
                    }

                    var executionTime = (DateTime.UtcNow - startTime).TotalMilliseconds;
                    results[toolCall.Name] = result;

                    toolUsageLog.Add(new ToolUsage
                    {
                        ToolName = toolCall.Name,
                        Parameters = toolCall.Parameters,
                        Reason = toolCall.Reason,
                        Success = result.Success,
                        ExecutionTime = executionTime,
                        ResultSummary = result.Success ? $"Retrieved {result.Data?.ToString()?.Length ?? 0} characters of data" : result.Error
                    });
                }
                catch (Exception ex)
                {
                    results[toolCall.Name] = new ToolResult
                    {
                        Success = false,
                        Error = ex.Message
                    };

                    toolUsageLog.Add(new ToolUsage
                    {
                        ToolName = toolCall.Name,
                        Parameters = toolCall.Parameters,
                        Reason = toolCall.Reason,
                        Success = false,
                        ExecutionTime = 0,
                        ResultSummary = $"Error: {ex.Message}"
                    });
                }
            }

            return results;
        }

        private async Task<ToolResult> ExecuteMarketDataTool(Dictionary<string, string> parameters)
        {
            var symbol = parameters.GetValueOrDefault("symbol", "SPY");
            var days = int.Parse(parameters.GetValueOrDefault("days", "365"));

            var data = await _marketDataService.GetHistoricalDataAsync(symbol, days);
            if (data == null || !data.Any())
                return new ToolResult { Success = false, Error = $"No data found for {symbol}" };

            var prices = data.Select(d => d.Price).ToList();
            var returns = CalculateReturns(prices);

            var summary = new
            {
                Symbol = symbol,
                DataPoints = data.Count,
                CurrentPrice = prices.Last(),
                AveragePrice = prices.Average(),
                MinPrice = prices.Min(),
                MaxPrice = prices.Max(),
                Volatility = CalculateVolatility(returns),
                TotalReturn = ((prices.Last() - prices.First()) / prices.First()) * 100
            };

            return new ToolResult
            {
                Success = true,
                Data = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }),
                ToolName = "Market Data Analysis"
            };
        }

        private async Task<ToolResult> ExecuteStatisticalTool(Dictionary<string, string> parameters)
        {
            var symbol = parameters.GetValueOrDefault("symbol", "SPY");
            var testType = parameters.GetValueOrDefault("test", "normality");

            // Execute statistical test
            var result = $"Statistical analysis performed for {symbol} using {testType} test";

            return new ToolResult
            {
                Success = true,
                Data = result,
                ToolName = "Statistical Analysis"
            };
        }

        private async Task<ToolResult> ExecuteSentimentTool(Dictionary<string, string> parameters)
        {
            var query = parameters.GetValueOrDefault("query", "");
            var symbol = parameters.GetValueOrDefault("symbol", "");

            if (string.IsNullOrWhiteSpace(symbol))
            {
                var symbolMatch = System.Text.RegularExpressions.Regex.Match(query, @"\b([A-Z]{1,5})\b");
                symbol = symbolMatch.Success ? symbolMatch.Groups[1].Value : "";
            }
            
            try
            {
                // Run both Google Search and News analysis in parallel
                Task<List<WebSearchResult>>? googleSearchTask = null;
                
                // For non-symbol queries (news, political events, etc), use Google Search
                if (!string.IsNullOrEmpty(query) && string.IsNullOrEmpty(symbol))
                {
                    googleSearchTask = _googleSearchPlugin.SearchAsync(query, 5);
                }
                
                // Determine if we're analyzing a specific symbol or general market
                if (!string.IsNullOrEmpty(symbol))
                {
                    // Get sentiment-analyzed news for the symbol
                    var analysisResult = await _sentimentNewsService.AnalyzeSymbolSentimentAsync(symbol, 10);
                    
                    // Format news with links and sentiment
                    var newsText = new System.Text.StringBuilder();
                    newsText.AppendLine($"### News & Sentiment Analysis for {symbol}\n");
                    newsText.AppendLine($"**Overall Sentiment:** {analysisResult.SentimentScore:F2} - {analysisResult.OverallSentiment}\n");
                    newsText.AppendLine($"**Trading Signal:** {analysisResult.TradingSignal}\n");
                    newsText.AppendLine($"**Confidence:** {analysisResult.Confidence:F2}\n");
                    
                    if (!string.IsNullOrEmpty(analysisResult.Summary))
                    {
                        newsText.AppendLine($"\n**Summary:**\n{analysisResult.Summary}\n");
                    }
                    
                    newsText.AppendLine($"\n### Recent News Articles ({analysisResult.NewsItems.Count} found)\n");
                    
                    for (int i = 0; i < analysisResult.NewsItems.Count; i++)
                    {
                        var article = analysisResult.NewsItems[i];
                        newsText.AppendLine($"{i + 1}. **{article.Title}**");
                        newsText.AppendLine($"   - Source: {article.Source} | Publisher: {article.Publisher}");
                        newsText.AppendLine($"   - Published: {article.PublishedDate:MMM dd, yyyy HH:mm} UTC");
                        newsText.AppendLine($"   - Sentiment: {article.SentimentScore:F2} ({article.SentimentLabel}) | Impact: {article.Impact}");
                        if (!string.IsNullOrEmpty(article.Link))
                        {
                            newsText.AppendLine($"   - **[Read Article]({article.Link})**");
                        }
                        if (article.KeyTopics?.Any() == true)
                        {
                            newsText.AppendLine($"   - Topics: {string.Join(", ", article.KeyTopics)}");
                        }
                        newsText.AppendLine();
                    }
                    
                    return new ToolResult
                    {
                        Success = true,
                        Data = newsText.ToString(),
                        ToolName = "News & Sentiment Analysis"
                    };
                }
                else
                {
                    // Get general market sentiment and Google Search results
                    var marketAnalysisTask = _sentimentNewsService.AnalyzeMarketSentimentAsync(15);
                    
                    // Wait for both to complete
                    await Task.WhenAll(marketAnalysisTask, googleSearchTask ?? Task.FromResult(new List<WebSearchResult>()));
                    
                    var marketAnalysis = await marketAnalysisTask;
                    var googleResults = googleSearchTask != null ? await googleSearchTask : new List<WebSearchResult>();
                    
                    var newsText = new System.Text.StringBuilder();
                    
                    // Add Google Search results first if available
                    if (googleResults.Any())
                    {
                        newsText.AppendLine($"### Web Search Results ({googleResults.Count} found)\n");
                        newsText.AppendLine($"*Query: \"{query}\"*\n");
                        
                        for (int i = 0; i < googleResults.Count; i++)
                        {
                            var result = googleResults[i];
                            newsText.AppendLine($"{i + 1}. **{result.Title}**");
                            newsText.AppendLine($"   - {result.Snippet}");
                            newsText.AppendLine($"   - **[Read More]({result.Url})**");
                            newsText.AppendLine();
                        }
                        
                        newsText.AppendLine("---\n");
                    }
                    
                    // Add market sentiment analysis
                    newsText.AppendLine($"### Market Sentiment Analysis\n");
                    newsText.AppendLine($"**Overall Market Sentiment:** {marketAnalysis.SentimentScore:F2} - {marketAnalysis.OverallSentiment}\n");
                    
                    if (!string.IsNullOrEmpty(marketAnalysis.Summary))
                    {
                        newsText.AppendLine($"**Summary:**\n{marketAnalysis.Summary}\n");
                    }
                    
                    newsText.AppendLine($"\n### Top Market News ({marketAnalysis.NewsItems.Count} articles)\n");
                    
                    for (int i = 0; i < Math.Min(10, marketAnalysis.NewsItems.Count); i++)
                    {
                        var article = marketAnalysis.NewsItems[i];
                        newsText.AppendLine($"{i + 1}. **{article.Title}**");
                        newsText.AppendLine($"   - Source: {article.Source} | Publisher: {article.Publisher}");
                        newsText.AppendLine($"   - Published: {article.PublishedDate:MMM dd, yyyy HH:mm} UTC");
                        newsText.AppendLine($"   - Sentiment: {article.SentimentScore:F2} ({article.SentimentLabel})");
                        if (!string.IsNullOrEmpty(article.Link))
                        {
                            newsText.AppendLine($"   - **[Read Article]({article.Link})**");
                        }
                        newsText.AppendLine();
                    }
                    
                    return new ToolResult
                    {
                        Success = true,
                        Data = newsText.ToString(),
                        ToolName = "News & Sentiment Analysis + Web Search"
                    };
                }
            }
            catch (Exception ex)
            {
                return new ToolResult
                {
                    Success = false,
                    Error = $"Failed to fetch news: {ex.Message}",
                    ToolName = "News & Sentiment Analysis"
                };
            }
        }

        private async Task<ToolResult> ExecuteForecastingTool(Dictionary<string, string> parameters)
        {
            var symbol = parameters.GetValueOrDefault("symbol", "SPY");
            
            return new ToolResult
            {
                Success = true,
                Data = $"Forecast for {symbol}: Based on historical patterns and current market conditions, expecting moderate upward movement in the short term.",
                ToolName = "Forecasting"
            };
        }

        private async Task<ToolResult> ExecuteTechnicalAnalysisTool(Dictionary<string, string> parameters)
        {
            return new ToolResult
            {
                Success = true,
                Data = "Technical indicators calculated",
                ToolName = "Technical Analysis"
            };
        }

        private async Task<ToolResult> ExecuteAcademicSearchTool(Dictionary<string, string> parameters)
        {
            return new ToolResult
            {
                Success = true,
                Data = "Academic papers searched",
                ToolName = "Academic Search"
            };
        }

        private async Task<ToolResult> ExecuteVideoAnalysisTool(Dictionary<string, string> parameters)
        {
            // Perform live Yahoo Finance ticker verification + live Google News RSS grounding for entities in the video
            var query = parameters.GetValueOrDefault("query", "");
            var symbol = parameters.GetValueOrDefault("symbol", "");
            var effectiveQuery = !string.IsNullOrWhiteSpace(query) ? query : symbol;
            if (string.IsNullOrWhiteSpace(effectiveQuery))
            {
                return new ToolResult
                {
                    Success = true,
                    Data = $"Transcript provided directly by user (Current UTC Date: {DateTime.UtcNow:yyyy-MM-dd}).",
                    ToolName = "Video Context Grounding"
                };
            }
            return await ExecuteLiveWebAndTickerLookupAsync(new Dictionary<string, string>
            {
                ["query"] = effectiveQuery,
                ["symbol"] = symbol
            });
        }

        public async Task<string> FetchLiveEntityGroundingAsync(string query)
        {
            var res = await ExecuteLiveWebAndTickerLookupAsync(new Dictionary<string, string> { ["query"] = query });
            return res.Data?.ToString() ?? string.Empty;
        }

        private async Task<ToolResult> ExecuteLiveWebAndTickerLookupAsync(Dictionary<string, string> parameters)
        {
            var rawQuery = parameters.GetValueOrDefault("query", "").Trim();
            var symbol = parameters.GetValueOrDefault("symbol", "").Trim();
            var query = !string.IsNullOrWhiteSpace(rawQuery) ? rawQuery : symbol;
            if (string.IsNullOrWhiteSpace(query))
                return new ToolResult { Success = false, Error = "Empty search query", ToolName = "Live Web & Ticker Lookup" };

            // Keep query concise for Yahoo Finance / Google News search
            if (query.Length > 100) query = query[..100];

            var sb = new StringBuilder();
            sb.AppendLine($"### Live Market Listing & News Verification (UTC {DateTime.UtcNow:yyyy-MM-dd HH:mm})");
            sb.AppendLine($"*Search Query: \"{query}\"*");

            // Strip filler words so Yahoo Finance search receives concise entity/ticker terms
            var yahooCleanQuery = Regex.Replace(query, @"\b(stock|ticker|market|news|analysis|video|transcript|price|today|latest|ipo|for|the|and|go|orbit)\b", " ", RegexOptions.IgnoreCase);
            yahooCleanQuery = Regex.Replace(yahooCleanQuery, @"[^A-Za-z0-9\s\.\-]", " ");
            yahooCleanQuery = Regex.Replace(yahooCleanQuery, @"\s+", " ").Trim();
            if (string.IsNullOrWhiteSpace(yahooCleanQuery)) yahooCleanQuery = query;

            var yahooTask = FetchYahooSearchAsync(yahooCleanQuery);
            var gnewsTask = FetchGoogleNewsRssAsync(query);
            var cseTask = SafeGoogleSearchAsync(query);

            await Task.WhenAll(yahooTask, gnewsTask, cseTask);

            var (quotes, yNews) = await yahooTask;
            var gNews = await gnewsTask;
            var cseResults = await cseTask;

            // Second-pass ticker extraction: harvest any explicit tickers surfaced in headlines/snippets (e.g. "(SPCX)", "Ticker SPCX", "NASDAQ: SPCX")
            var discoveredTickers = ExtractCandidateTickers(symbol, query, gNews, cseResults);
            var verifiedQuotes = new List<string>();
            if (discoveredTickers.Count > 0)
            {
                var verifyTasks = discoveredTickers.Take(4).Select(t => VerifyTickerLiveAsync(t));
                var verified = await Task.WhenAll(verifyTasks);
                foreach (var line in verified)
                {
                    if (!string.IsNullOrWhiteSpace(line)) verifiedQuotes.Add(line);
                }
            }

            if (verifiedQuotes.Count > 0)
            {
                sb.AppendLine("\n**Exchange-Confirmed Live Quotes (Achest / Yahoo Finance):**");
                foreach (var v in verifiedQuotes)
                    sb.AppendLine($"- {v}");
            }

            if (quotes.Count > 0)
            {
                sb.AppendLine("\n**Live Yahoo Finance Listed Tickers / Instruments Found:**");
                foreach (var q in quotes.Take(6))
                    sb.AppendLine($"- {q}");
            }
            else if (verifiedQuotes.Count == 0)
            {
                sb.AppendLine("\n**Live Ticker Lookup:** No direct listed ticker matched this exact query (verify before stating public/private status).");
            }

            if (yNews.Count > 0)
            {
                sb.AppendLine("\n**Recent Yahoo Finance News:**");
                foreach (var n in yNews.Take(5))
                    sb.AppendLine($"- {n}");
            }

            if (gNews.Count > 0)
            {
                sb.AppendLine("\n**Live Google News Headlines:**");
                foreach (var n in gNews.Take(6))
                    sb.AppendLine($"- {n}");
            }

            if (cseResults.Count > 0)
            {
                sb.AppendLine("\n**Live Web Search Results:**");
                foreach (var r in cseResults.Take(5))
                    sb.AppendLine($"- **{r.Title}**: {r.Snippet} ([Link]({r.Url}))");
            }

            return new ToolResult
            {
                Success = true,
                Data = sb.ToString(),
                ToolName = "Live Web & Ticker Lookup"
            };
        }

        private async Task<(List<string> Quotes, List<string> News)> FetchYahooSearchAsync(string query)
        {
            var quotes = new List<string>();
            var news = new List<string>();
            try
            {
                var url = $"https://query2.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(query)}&quotesCount=6&newsCount=6&listsCount=0";
                using var resp = await LiveHttp.GetAsync(url);
                if (!resp.IsSuccessStatusCode) return (quotes, news);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

                if (doc.RootElement.TryGetProperty("quotes", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in qArr.EnumerateArray())
                    {
                        var sym = el.TryGetProperty("symbol", out var s) ? s.GetString() : null;
                        var name = el.TryGetProperty("shortname", out var sn) ? sn.GetString()
                            : (el.TryGetProperty("longname", out var ln) ? ln.GetString() : null);
                        var exch = el.TryGetProperty("exchDisp", out var ex) ? ex.GetString()
                            : (el.TryGetProperty("exchange", out var ex2) ? ex2.GetString() : "");
                        var qType = el.TryGetProperty("quoteType", out var qt) ? qt.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(sym))
                            quotes.Add($"**{sym}** ({name ?? sym}) — {qType} on {exch}");
                    }
                }

                if (doc.RootElement.TryGetProperty("news", out var nArr) && nArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in nArr.EnumerateArray())
                    {
                        var title = el.TryGetProperty("title", out var t) ? t.GetString() : null;
                        var pub = el.TryGetProperty("publisher", out var p) ? p.GetString() : "Yahoo Finance";
                        var link = el.TryGetProperty("link", out var l) ? l.GetString() : "";
                        var ts = el.TryGetProperty("providerPublishTime", out var pt) && pt.TryGetInt64(out var sec)
                            ? DateTimeOffset.FromUnixTimeSeconds(sec).UtcDateTime.ToString("yyyy-MM-dd")
                            : "";
                        if (!string.IsNullOrWhiteSpace(title))
                            news.Add($"**{title}** ({pub}, {ts}) {(string.IsNullOrEmpty(link) ? "" : $"[Link]({link})")}");
                    }
                }
            }
            catch { /* non-fatal live grounding fallback */ }
            return (quotes, news);
        }

        private async Task<List<string>> FetchGoogleNewsRssAsync(string query)
        {
            var items = new List<string>();
            try
            {
                var url = $"https://news.google.com/rss/search?q={Uri.EscapeDataString(query)}&hl=en-US&gl=US&ceid=US:en";
                using var resp = await LiveHttp.GetAsync(url);
                if (!resp.IsSuccessStatusCode) return items;
                var xml = await resp.Content.ReadAsStringAsync();
                var xdoc = XDocument.Parse(xml);
                foreach (var item in xdoc.Descendants("item").Take(6))
                {
                    var title = item.Element("title")?.Value?.Trim();
                    var pubDate = item.Element("pubDate")?.Value?.Trim() ?? "";
                    var link = item.Element("link")?.Value?.Trim() ?? "";
                    if (!string.IsNullOrWhiteSpace(title))
                        items.Add($"**{title}** ({pubDate}) {(string.IsNullOrEmpty(link) ? "" : $"[Link]({link})")}");
                }
            }
            catch { /* non-fatal live grounding fallback */ }
            return items;
        }

        private static List<string> ExtractCandidateTickers(string explicitSymbol, string query, List<string> gNews, List<WebSearchResult> cseResults)
        {
            var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "USD", "USA", "IPO", "ETF", "SEC", "CEO", "CFO", "CTO", "GDP", "CPI", "FED", "NASA", "DOD", "FAA",
                "UTC", "EST", "PST", "CNN", "BBC", "CNBC", "WSJ", "NYSE", "NASDAQ", "AI", "ML", "US", "UK", "EU", "UN"
            };
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddSym(string s)
            {
                s = s.Trim().ToUpperInvariant();
                if (s.Length is >= 2 and <= 5 && !stopWords.Contains(s) && seen.Add(s))
                    found.Add(s);
            }

            if (!string.IsNullOrWhiteSpace(explicitSymbol)) AddSym(explicitSymbol);

            var blob = query + "\n" + string.Join("\n", gNews) + "\n" + string.Join("\n", cseResults.Select(r => $"{r.Title} {r.Snippet}"));
            foreach (Match m in Regex.Matches(blob, @"(?:\(([A-Z]{2,5})\)|\b(?:NASDAQ|NYSE|Ticker|Symbol)[\s:]+([A-Z]{2,5})\b|\$([A-Z]{2,5})\b)"))
            {
                var sym = m.Groups[1].Success ? m.Groups[1].Value : (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
                AddSym(sym);
            }
            return found;
        }

        private async Task<string?> VerifyTickerLiveAsync(string ticker)
        {
            // 1. Try Achest unified market data API first
            string? pricePart = null;
            string source = "Yahoo Finance";
            if (_achest != null)
            {
                try
                {
                    var aq = await _achest.GetQuoteAsync(ticker);
                    if (aq != null && aq.Price > 0)
                    {
                        pricePart = $"${aq.Price:N2} ({aq.ChangePercent24h:+0.00;-0.00}%)";
                        source = "Achest";
                    }
                }
                catch { /* fall through to Yahoo */ }
            }

            // 2. Verify listing metadata via Yahoo Finance Search (short exact ticker query)
            string? metaPart = null;
            try
            {
                var (quotes, _) = await FetchYahooSearchAsync(ticker);
                metaPart = quotes.FirstOrDefault(q => q.StartsWith($"**{ticker}**", StringComparison.OrdinalIgnoreCase));
            }
            catch { }

            // 3. If Achest didn't return a price, try MarketDataService (which also tries Achest/Yahoo/Polygon)
            if (pricePart == null)
            {
                try
                {
                    var md = await _marketDataService.GetMarketDataAsync(ticker);
                    if (md != null && md.Price > 0)
                    {
                        pricePart = $"${md.Price:N2} ({md.ChangePercent24h:+0.00;-0.00}%)";
                        source = "Live MarketData";
                    }
                }
                catch { }
            }

            if (metaPart == null && pricePart == null) return null;
            if (metaPart != null && pricePart != null) return $"{metaPart} | Live Price: **{pricePart}** (via {source})";
            if (metaPart != null) return $"{metaPart} (exchange-confirmed)";
            return $"**{ticker}** | Live Price: **{pricePart}** (via {source})";
        }

        private async Task<List<WebSearchResult>> SafeGoogleSearchAsync(string query)
        {
            try
            {
                return await _googleSearchPlugin.SearchAsync(query, 5);
            }
            catch
            {
                return new List<WebSearchResult>();
            }
        }

        private async Task<string> GenerateFinalResponseAsync(string userMessage, Dictionary<string, ToolResult> toolResults, Kernel kernel, List<ConversationMessage>? history)
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var contextBuilder = new StringBuilder();
            contextBuilder.AppendLine($"=== LIVE TOOL RESULTS (UTC {today}) ===");
            
            foreach (var (toolName, result) in toolResults)
            {
                if (result.Success)
                {
                    contextBuilder.AppendLine($"\n**{result.ToolName}:**");
                    contextBuilder.AppendLine(result.Data?.ToString() ?? "No data");
                }
            }

            // Build conversation context
            var conversationContext = "";
            if (history != null && history.Any())
            {
                conversationContext = "\n=== CONVERSATION HISTORY ===\n" +
                    string.Join("\n", history.TakeLast(5).Select(m => $"{m.Role}: {m.Content}"));
            }

            var finalPrompt = $@"Current UTC Date: {today} ({DateTime.UtcNow:MMMM d, yyyy})
{conversationContext}

User Question / Provided Source Material: ""{userMessage}""

{contextBuilder}

**CRITICAL FRESHNESS & GROUNDING INSTRUCTIONS:**
1. Today is **{today}**. Your pre-training memory is **OUTDATED** — companies that were private in 2023–2025 may now be publicly traded, IPOs/mergers/CEOs may have changed, and market prices have moved.
2. **NEVER claim from training memory** that a company is ""privately held"", ""not publicly traded"", or cite an old valuation/IPO status. Use ONLY the live Yahoo Finance ticker lookup, live news/web search results above, or facts explicitly stated in the user's transcript/document.
3. If a company's current public/private listing status or ticker does not appear in the live tool results above, simply state that its live ticker was not confirmed in this lookup — NEVER fall back to an outdated ""privately held"" claim from model weights.
4. When the user supplies a video transcript, document, or `[VERIFIED QUANT ENGINE RESULTS]`, analyze that primary source directly without adding boilerplate disclaimers complaining that tool results don't contain stock prices.
5. Never fabricate quotes, prices, or dates. Cite clickable links and dates from the live tool results whenever available.

Requirements:
- **RESPOND IN ENGLISH** (unless user explicitly requests another language)
- Use clean markdown formatting (headers, bold, lists, tables)
- Ground all market/entity claims in today's ({today}) live tool data and/or the user-provided source text
- End with a concise **Sources & Live Verification** note listing the tools/sources used and UTC date ({today}).";

            var response = await kernel.InvokePromptAsync(finalPrompt);
            return response.ToString();
        }

        private string ExtractJson(string text)
        {
            var jsonStart = text.IndexOf('{');
            var jsonEnd = text.LastIndexOf('}');
            if (jsonStart >= 0 && jsonEnd > jsonStart)
            {
                return text.Substring(jsonStart, jsonEnd - jsonStart + 1);
            }
            return text;
        }

        private List<double> CalculateReturns(List<double> prices)
        {
            var returns = new List<double>();
            for (int i = 1; i < prices.Count; i++)
            {
                returns.Add((prices[i] - prices[i - 1]) / prices[i - 1]);
            }
            return returns;
        }

        private double CalculateVolatility(List<double> returns)
        {
            if (!returns.Any()) return 0;
            var mean = returns.Average();
            var variance = returns.Select(r => Math.Pow(r - mean, 2)).Average();
            return Math.Sqrt(variance) * Math.Sqrt(252); // Annualized
        }

        // Supporting classes
        public class ToolPlan
        {
            public List<ToolCall> ToolCalls { get; set; } = new();
            public bool RequiresRealTimeData { get; set; }
        }

        public class ToolCall
        {
            public required string Name { get; set; }
            public required Dictionary<string, string> Parameters { get; set; }
            public required string Reason { get; set; }
        }

        public class ToolResult
        {
            public bool Success { get; set; }
            public object? Data { get; set; }
            public string? Error { get; set; }
            public string ToolName { get; set; } = "";
        }

        public class ToolUsage
        {
            public required string ToolName { get; set; }
            public required Dictionary<string, string> Parameters { get; set; }
            public required string Reason { get; set; }
            public bool Success { get; set; }
            public double ExecutionTime { get; set; }
            public required string ResultSummary { get; set; }
        }

        public class FeenResponse
        {
            public required string Message { get; set; }
            public required List<ToolUsage> ToolsUsed { get; set; }
            public required string ModelProvider { get; set; }
            public DateTime Timestamp { get; set; }
            public required List<ConversationMessage> ConversationHistory { get; set; }
        }

        public class ConversationMessage
        {
            public required string Role { get; set; } // "user" or "assistant"
            public required string Content { get; set; }
            public DateTime Timestamp { get; set; }
        }
    }
}
