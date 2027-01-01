using QuantResearchAgent.Services;
using QuantResearchAgent.Services.Agents;
using QuantResearchAgent.Services.DataPlatform;
using QuantResearchAgent.Services.News;
using QuantResearchAgent.Services.Portfolio;
using QuantResearchAgent.Services.Python;
using QuantResearchAgent.Services.Quant;
using QuantResearchAgent.Services.ResearchAgents;
using QuantResearchAgent.Services.Security;
using QuantResearchAgent.Services.Storage;
using QuantResearchAgent.Services.Trading;
using QuantResearchAgent.Plugins;
using Feen.Services;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Embeddings;
using Microsoft.SemanticKernel.Memory;
using Microsoft.SemanticKernel.Connectors.Qdrant;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using Qdrant.Client;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.StaticFiles;
using System.IO.Compression;
using Server.Services;

#pragma warning disable SKEXP0001 // Type is for evaluation purposes only and is subject to change or removal in future updates
#pragma warning disable SKEXP0010 // Type is for evaluation purposes only and is subject to change or removal in future updates
#pragma warning disable SKEXP0050 // Type is for evaluation purposes only and is subject to change or removal in future updates

// Web startup only.
// Add/modify web API and web host service registrations in this file.
// Do not add web registrations to root Program.cs (CLI startup).
var builder = WebApplication.CreateBuilder(args);

// Add configuration from main FeenQR project (root level)
// First try local (WebApp/Server), then fall back to root FeenQR project
var rootConfig = Path.Combine(Directory.GetCurrentDirectory(), "../../appsettings.json");
if (!File.Exists("appsettings.json") && File.Exists(rootConfig))
{
    builder.Configuration
        .AddJsonFile(rootConfig, optional: false, reloadOnChange: true);
}
else
{
    builder.Configuration
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
        .AddJsonFile(rootConfig, optional: true, reloadOnChange: true);
}

// Persist ASP.NET DataProtection keys so container restarts don't invalidate keys or log warnings
var dpKeysDir = Path.Combine(Directory.GetCurrentDirectory(), "logs", "dp-keys");
Directory.CreateDirectory(dpKeysDir);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dpKeysDir));

// Add services to the container
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
    {
        "application/json",
        "application/javascript",
        "text/javascript",
        "text/css",
        "image/svg+xml"
    });
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.AddControllers(options =>
    options.Filters.Add<Server.Filters.ApiExceptionFilter>())
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });
builder.Services.AddRazorPages();
builder.Services.AddSignalR();
builder.Services.AddOpenApi();

// Add CORS for Blazor WebAssembly
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowBlazorWasm",
        policy =>
        {
            // Same-origin by default (Blazor WASM + Gloom are served by this host). Opt in to extra origins via Cors:AllowedOrigins.
            var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
            if (origins.Length > 0)
                policy.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader();
        });
});

// Register Semantic Kernel with OpenAI or DeepSeek
builder.Services.AddSingleton<Kernel>(sp => 
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var kernelBuilder = Kernel.CreateBuilder();
    
    // Try DeepSeek first, then fall back to OpenAI
    var deepSeekKey = configuration["DeepSeek:ApiKey"];
    var deepSeekModel = configuration["DeepSeek:ModelId"] ?? "deepseek-chat";
    var deepSeekEndpoint = configuration["DeepSeek:Endpoint"] ?? "https://api.deepseek.com";
    
    var openAiKey = configuration["OpenAI:ApiKey"];
    var openAiModel = configuration["OpenAI:ModelId"] ?? "gpt-4o-mini";
    
    if (!string.IsNullOrEmpty(deepSeekKey))
    {
        // Use DeepSeek with OpenAI-compatible endpoint
        kernelBuilder.AddOpenAIChatCompletion(
            modelId: deepSeekModel,
            apiKey: deepSeekKey,
            endpoint: new Uri($"{deepSeekEndpoint}/v1")
        );
    }
    else if (!string.IsNullOrEmpty(openAiKey))
    {
        kernelBuilder.AddOpenAIChatCompletion(openAiModel, openAiKey);
    }
    
    return kernelBuilder.Build();
});

// Register Qdrant client for direct access (using gRPC port 6334)
var qdrantHost = Environment.GetEnvironmentVariable("QDRANT_HOST")
    ?? builder.Configuration["Qdrant:Host"]
    ?? "localhost";
var qdrantPortValue = Environment.GetEnvironmentVariable("QDRANT_PORT")
    ?? builder.Configuration["Qdrant:Port"];
var qdrantPort = int.TryParse(qdrantPortValue, out var parsedQdrantPort)
    ? parsedQdrantPort
    : 6334;
builder.Services.AddSingleton<QdrantClient>(_ => new QdrantClient(qdrantHost, port: qdrantPort, https: false));

// Register embedding service for RAG
builder.Services.AddSingleton<ITextEmbeddingGenerationService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var openAiKey = configuration["OpenAI:ApiKey"];
    
    if (string.IsNullOrEmpty(openAiKey))
    {
        throw new InvalidOperationException("OpenAI API key is required for RAG functionality");
    }
    
    return new OpenAITextEmbeddingGenerationService("text-embedding-3-small", openAiKey);
});

// Register semantic memory - Qdrant persistence via custom implementation
builder.Services.AddSingleton<ISemanticTextMemory>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var openAiKey = configuration["OpenAI:ApiKey"];
    var embeddingModel = "text-embedding-3-small";
    
    if (string.IsNullOrEmpty(openAiKey))
    {
        throw new InvalidOperationException("OpenAI API key required for RAG");
    }
    
    // Create embedding service
    var embeddingService = new OpenAITextEmbeddingGenerationService(embeddingModel, openAiKey);
    
    // Use VolatileMemoryStore as interface, actual persistence handled by Qdrant in PaperRAGService
    var memoryStore = new VolatileMemoryStore();
    
    return new SemanticTextMemory(memoryStore, embeddingService);
});

// Register FeenQR services
builder.Services.AddHttpClient().ConfigureHttpClientDefaults(http => 
{
    // Configure proxy if enabled
    var proxyEnabled = builder.Configuration.GetValue<bool>("Proxy:Enabled");
    var proxyAddress = builder.Configuration["Proxy:Address"];
    
    if (proxyEnabled && !string.IsNullOrEmpty(proxyAddress))
    {
        var proxyUsername = builder.Configuration["Proxy:Username"];
        var proxyPassword = builder.Configuration["Proxy:Password"];
        var bypassOnLocal = builder.Configuration.GetValue<bool>("Proxy:BypassOnLocal", true);
        
        http.ConfigurePrimaryHttpMessageHandler(() =>
        {
            var proxy = new System.Net.WebProxy(proxyAddress, bypassOnLocal);
            
            if (!string.IsNullOrEmpty(proxyUsername))
            {
                proxy.Credentials = new System.Net.NetworkCredential(proxyUsername, proxyPassword);
            }
            
            var handler = new HttpClientHandler
            {
                Proxy = proxy,
                UseProxy = true
            };
            
            Console.WriteLine($"✓ Proxy configured: {proxyAddress}");
            return handler;
        });
    }
    
    // Bounded default timeout (2 min) so hung external endpoints don't pin sockets for 10 min
    http.ConfigureHttpClient(client => client.Timeout = TimeSpan.FromMinutes(2));
});
builder.Services.AddSingleton<SqliteCacheStore>();
builder.Services.AddSingleton<SecureCredentialVault>();
builder.Services.AddSingleton<MarketDataHub>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MarketDataHub>());
builder.Services.AddSingleton<ConnectorCatalogService>();
builder.Services.AddSingleton<DataMappingEngine>();
builder.Services.AddSingleton<PythonExecutionPool>();
builder.Services.AddSingleton<PersistentPythonWorker>();
builder.Services.AddSingleton<PortfolioLedgerEngine>();
builder.Services.AddSingleton<TreasuryYieldCurveService>();
builder.Services.AddSingleton<ActionCenterService>();
builder.Services.AddSingleton<PortfolioReplicationService>();
builder.Services.AddSingleton<NewsIntelligencePipeline>();
builder.Services.AddSingleton<ToolResultStore>();
builder.Services.AddSingleton<AgentJobRegistry>();
builder.Services.AddSingleton<AgentMcpBridge>();
builder.Services.AddSingleton<TaskStateStore>();
builder.Services.AddSingleton<AgenticMemoryStore>();
builder.Services.AddSingleton<StepReflector>();
builder.Services.AddSingleton<AgenticTaskRunner>();
builder.Services.AddSingleton<LeanDataService>();
builder.Services.AddSingleton<LeanStrategyPipelineService>();
builder.Services.AddSingleton<StrategyTextParser>();
builder.Services.AddSingleton<DataRequirementAdvisor>();
// Arithmax Chest (achest) — unified data API for all providers.
// Must be registered before the data services below so they receive it via DI.
// Each consumer gets its OWN factory-created HttpClient (proxy/timeout defaults applied, pooled handlers rotated),
// so one service mutating DefaultRequestHeaders can never leak credentials/headers into another service.
builder.Services.AddTransient<HttpClient>(sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient());
builder.Services.AddSingleton<AdvancedRiskAnalyticsService>();
builder.Services.AddSingleton<CounterpartyRiskService>();
builder.Services.AddSingleton<AchestClient>(sp =>
    new AchestClient(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILogger<AchestClient>>()
    )
);
builder.Services.AddSingleton<AchestService>();
builder.Services.AddSingleton<AlpacaService>();
builder.Services.AddSingleton<AlphaVantageService>();
builder.Services.AddSingleton<FinancialModelingPrepService>();
builder.Services.AddSingleton<FinnhubService>();
builder.Services.AddSingleton<TiingoService>();
builder.Services.AddSingleton<YahooFinanceService>();
builder.Services.AddSingleton<YFinanceApiService>();
builder.Services.AddSingleton<Server.Services.QuantBacktestEngine>();
builder.Services.AddSingleton<Server.Services.QuantOptionsEngine>();
builder.Services.AddSingleton<Server.Services.QuantFundamentalEngine>();
builder.Services.AddSingleton<Server.Services.QuantGlobalMacroEngine>();
builder.Services.AddSingleton<Server.Services.QuantCrossSectionalEngine>();
builder.Services.AddSingleton<Server.Services.QuantPortfolioBacktestEngine>();
builder.Services.AddSingleton<Server.Services.QuantRegimeMonteCarloEngine>();
builder.Services.AddSingleton<Server.Services.QuantMarketsCreditEngine>();
builder.Services.AddSingleton<Server.Services.QuantPositioningRatesEngine>();
builder.Services.AddSingleton<Server.Services.QuantGlobalIntelEngine>();
builder.Services.AddSingleton<Server.Services.QuantSupplyChainGovEngine>();
builder.Services.AddSingleton<Server.Services.QuantExtendedIntelEngine>();
builder.Services.AddSingleton<Server.Services.QuantResearchStore>();
builder.Services.AddSingleton<Server.Services.QuantNotebookEngine>();
builder.Services.AddSingleton<PolygonService>();
builder.Services.AddSingleton<DeepSeekService>();
builder.Services.AddSingleton<OpenAIService>();

// Register research dependencies (before EnhancedFundamentalAnalysisService)
builder.Services.AddSingleton<MarketDataService>();
builder.Services.AddSingleton<StatisticalTestingService>();
builder.Services.AddSingleton<TechnicalAnalysisService>();
builder.Services.AddSingleton<YFinanceNewsService>();
builder.Services.AddSingleton<FinvizNewsService>();
builder.Services.AddSingleton<NewsScrapingService>();
builder.Services.AddSingleton<UrlNewsScrapingService>();
builder.Services.AddSingleton<SocialMediaScrapingService>();
builder.Services.AddSingleton<NewsSentimentAnalysisService>();

// Register CompanyValuationService (needed by ComprehensiveStockAnalysisAgent and TradingTemplateGeneratorAgent)
// Now uses AchestService for fundamentals via unified API
builder.Services.AddSingleton<CompanyValuationService>(sp =>
    new CompanyValuationService(
        sp.GetRequiredService<Kernel>(),
        sp.GetRequiredService<ILogger<CompanyValuationService>>(),
        sp.GetRequiredService<AlpacaService>(),
        sp.GetRequiredService<YahooFinanceDataPlugin>(),
        sp.GetRequiredService<HttpClient>(),
        sp.GetRequiredService<AchestService>()
    )
);

// Register Research Agents
builder.Services.AddSingleton<ComprehensiveStockAnalysisAgent>();
builder.Services.AddSingleton<TradingTemplateGeneratorAgent>();

// Register enhanced article sentiment analysis services
// ⚠️ IMPORTANT: These services must also be registered in main Program.cs
// See SYNC_SERVICES.md for details
builder.Services.AddHttpClient<ArticleScraperService>()
    .ConfigureHttpClient((sp, client) =>
    {
        var config = sp.GetRequiredService<IConfiguration>();
        var timeoutSeconds = config.GetValue<int>("ArticleScraper:TimeoutSeconds", 10);
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5
    });
builder.Services.AddSingleton<ChunkGeneratorService>();

// Register NewsPipelineService (NewsAPI + yfinance + newspaper3k)
builder.Services.Configure<QuantResearchAgent.Models.NewsPipelineConfig>(options =>
{
    options.NewsApiKey = builder.Configuration["NewsAPI:ApiKey"] ?? "";
    options.NewsApiPageSize = builder.Configuration.GetValue<int>("NewsAPI:PageSize", 15);
    options.YfinanceMaxResults = builder.Configuration.GetValue<int>("Yfinance:MaxResults", 10);
    options.ScraperTimeoutSeconds = builder.Configuration.GetValue<int>("ArticleScraper:TimeoutSeconds", 10);
    options.MaxConcurrentScrapes = builder.Configuration.GetValue<int>("ArticleScraper:MaxConcurrency", 5);
    options.WordLimitPerArticle = builder.Configuration.GetValue<int>("ArticleScraper:WordLimitPerArticle", 3000);
});
builder.Services.AddHttpClient<QuantResearchAgent.Services.INewsPipelineService, QuantResearchAgent.Services.NewsPipelineService>()
    .ConfigureHttpClient((sp, client) =>
    {
        var config = sp.GetRequiredService<IConfiguration>();
        var timeoutSeconds = config.GetValue<int>("ArticleScraper:TimeoutSeconds", 10);
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5
    });
builder.Services.AddSingleton<EmbeddingService>();
builder.Services.AddSingleton<VectorStoreService>();


builder.Services.AddSingleton<WebDataExtractionService>();
builder.Services.AddSingleton<GoogleWebSearchPlugin>();
builder.Services.AddSingleton<IWebSearchPlugin, GoogleWebSearchPlugin>();
builder.Services.AddSingleton<YahooFinanceDataPlugin>();
builder.Services.AddSingleton<IFinancialDataPlugin, YahooFinanceDataPlugin>();
builder.Services.AddSingleton<LLMRouterService>();
builder.Services.AddSingleton<ILLMService>(sp => sp.GetRequiredService<LLMRouterService>());
builder.Services.AddSingleton<Server.Services.QuantMorningBriefEngine>();
builder.Services.AddSingleton<Server.Services.QuantHiringIntelEngine>();
builder.Services.AddSingleton<Server.Services.QuantSurfaceEngine>();
builder.Services.AddSingleton<AcademicResearchPaperAgent>();

// Register Fundamental Analysis services (after dependencies)
builder.Services.AddSingleton<EnhancedFundamentalAnalysisService>(sp =>
    new EnhancedFundamentalAnalysisService(
        sp.GetRequiredService<AlphaVantageService>(),
        sp.GetRequiredService<FinancialModelingPrepService>(),
        sp.GetRequiredService<FinnhubService>(),
        sp.GetRequiredService<TiingoService>(),
        sp.GetRequiredService<YFinanceApiService>(),
        sp.GetRequiredService<AlpacaService>(),
        sp.GetRequiredService<ILogger<EnhancedFundamentalAnalysisService>>(),
        sp.GetRequiredService<LLMRouterService>(),
        sp.GetRequiredService<AchestService>()
    )
);

// Register Research services
builder.Services.AddSingleton<ConversationalResearchService>();
builder.Services.AddSingleton<FeenRAGenticService>();
builder.Services.AddSingleton<AcademicResearchService>();
builder.Services.AddSingleton<YouTubeAnalysisService>();
builder.Services.AddSingleton<ReportGenerationService>();
builder.Services.AddSingleton<LinkedInScrapingService>();
builder.Services.AddSingleton<PaperRAGService>();
builder.Services.AddSingleton<MarketSentimentAgentService>();
builder.Services.AddSingleton<TimeSeriesAnalysisService>();
builder.Services.AddSingleton<CointegrationAnalysisService>();
builder.Services.AddSingleton<TimeSeriesForecastingService>();
builder.Services.AddSingleton<FeatureEngineeringService>();
builder.Services.AddSingleton<ModelValidationService>();
builder.Services.AddSingleton<AdvancedRiskService>();
builder.Services.AddSingleton<EarningsCallService>();
builder.Services.AddSingleton<SupplyChainService>();
builder.Services.AddSingleton<OrderBookAnalysisService>();
builder.Services.AddSingleton<MarketImpactService>();
builder.Services.AddSingleton<ExecutionService>();
builder.Services.AddSingleton<StrategyBuilderService>();
builder.Services.AddSingleton<NotebookService>();
builder.Services.AddSingleton<DataValidationService>();
builder.Services.AddSingleton<CorporateActionService>();
// Services that need their own HttpClient with specific BaseAddress
// Using AddHttpClient to avoid conflicts with shared HttpClient
builder.Services.AddHttpClient<WorldBankService>((sp, client) =>
{
    client.BaseAddress = new Uri("https://api.worldbank.org/v2/");
    client.DefaultRequestHeaders.Add("User-Agent", "QuantResearchAgent/1.0");
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddHttpClient<IMFService>((sp, client) =>
{
    client.BaseAddress = new Uri("https://www.imf.org/external/datamapper/api/v1/");
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddHttpClient<OECDService>((sp, client) =>
{
    client.BaseAddress = new Uri("https://stats.oecd.org/SDMX-JSON/");
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddHttpClient<AdvancedAlpacaService>((sp, client) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var baseUrl = config["Alpaca:BaseUrl"] ?? "https://paper-api.alpaca.markets";
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddHttpClient<FREDService>((sp, client) =>
{
    client.BaseAddress = new Uri("https://api.stlouisfed.org/fred");
    client.Timeout = TimeSpan.FromSeconds(30);
});

// Register other services that don't configure HttpClient BaseAddress
builder.Services.AddSingleton<AutoMLService>();
builder.Services.AddSingleton<ReinforcementLearningService>();
builder.Services.AddSingleton<WebIntelligenceService>();
builder.Services.AddSingleton<PatentAnalysisService>();
builder.Services.AddSingleton<FederalReserveService>();
builder.Services.AddSingleton<GlobalEconomicService>();
builder.Services.AddSingleton<GeopoliticalRiskService>();
builder.Services.AddSingleton<OptionsFlowService>();
builder.Services.AddSingleton<VolatilityTradingService>();
builder.Services.AddSingleton<AdvancedMicrostructureService>();



builder.Services.AddSingleton<SatelliteImageryAnalysisService>();
// Satellite imagery service enabled with Google OAuth and ESA Copernicus credentials
builder.Services.AddSingleton<PortContainerAnalysisService>();

// Register Portfolio Management services
builder.Services.AddSingleton<PortfolioService>();
builder.Services.AddSingleton<PortfolioOptimizationService>();
builder.Services.AddSingleton<AdvancedOptimizationService>();
builder.Services.AddSingleton<RiskManagementService>();
builder.Services.AddSingleton<MonteCarloService>();

// Register SEC Filings & Earnings services
builder.Services.AddSingleton<SecFilingsService>();
builder.Services.AddSingleton<EarningsService>();
// Also register the root SECFilingsService used by StockPitchService
builder.Services.AddSingleton<SECFilingsService>();

// Register Cointegration & Causality services
builder.Services.AddSingleton<CointegrationService>();
builder.Services.AddSingleton<CausalityService>();

// Register Model Interpretability service
builder.Services.AddSingleton<ModelInterpretabilityService>();

// Register Factor Model services
builder.Services.AddSingleton<FactorModelService>();
builder.Services.AddSingleton<FactorResearchService>();
builder.Services.AddSingleton<DynamicFactorService>();

// Register Reinforcement Learning web service
builder.Services.AddSingleton<ReinforcementLearningWebService>();

// Register Machine Learning service
builder.Services.AddSingleton<MachineLearningService>();

// Register Stock Pitch service
builder.Services.AddSingleton<StockPitchService>();

// Register Intelligent AI Assistant Service
builder.Services.AddSingleton<IntelligentAIAssistantService>();

// Register Telegram Bot Service (if configured)
var telegramToken = builder.Configuration["Telegram:BotToken"];
if (!string.IsNullOrEmpty(telegramToken))
{
    builder.Services.AddHostedService<TelegramBotService>();
    Console.WriteLine("✓ Telegram Bot Service registered");
}
else
{
    Console.WriteLine("⚠ Telegram Bot Token not configured. Skipping Telegram Bot Service registration.");
}

var app = builder.Build();

// Initialize VectorStoreService for Qdrant
using (var scope = app.Services.CreateScope())
{
    var vectorStore = scope.ServiceProvider.GetRequiredService<VectorStoreService>();
    await vectorStore.InitializeAsync();

    // Recover any interrupted agentic tasks from prior process runs (Running -> Paused)
    scope.ServiceProvider.GetRequiredService<TaskStateStore>().RecoverInterrupted();

    // Wire built-in FeenQR engine handlers into the unified ConnectorCatalogService
    var catalog = scope.ServiceProvider.GetRequiredService<ConnectorCatalogService>();
    var backtestEngine = scope.ServiceProvider.GetRequiredService<Server.Services.QuantBacktestEngine>();
    var intelEngine = scope.ServiceProvider.GetRequiredService<Server.Services.QuantGlobalIntelEngine>();
    var supplyEngine = scope.ServiceProvider.GetRequiredService<Server.Services.QuantSupplyChainGovEngine>();
    var optionsEngine = scope.ServiceProvider.GetRequiredService<Server.Services.QuantOptionsEngine>();

    catalog.AttachHandler("yahoo", async (cmd, args, ct) =>
    {
        if (!args.TryGetValue("symbol", out var sym) || string.IsNullOrWhiteSpace(sym))
            return TabularResult.Fail(new SourceError(SourceErrorKind.BadArgs, "symbol is required"));
        var range = args.TryGetValue("range", out var r) && !string.IsNullOrWhiteSpace(r) ? r : "1y";
        var bars = await backtestEngine.FetchDailyBarsAsync(sym, range, ct);
        var rows = bars.Select(b => new List<object?> { b.Date.ToString("yyyy-MM-dd"), b.Open, b.High, b.Low, b.Close, b.Volume }).ToList();
        var table = new TabularTable("ohlcv", [
            new("date", ColumnType.Date), new("open", ColumnType.Number), new("high", ColumnType.Number),
            new("low", ColumnType.Number), new("close", ColumnType.Number), new("volume", ColumnType.Integer)
        ], rows, DateTimeOffset.UtcNow);
        return TabularResult.Ok([table]);
    });

    catalog.AttachHandler("global_intel", async (cmd, args, ct) =>
    {
        if (string.Equals(cmd, "wire", StringComparison.OrdinalIgnoreCase))
        {
            int limit = args.TryGetValue("limit", out var l) && int.TryParse(l, out int n) ? n : 50;
            var wire = await intelEngine.GetIntelWireAsync(null, null, limit, ct);
            var rows = wire.Items.Select(i => new List<object?> { i.PublishedUtc, i.Source, i.Category, i.Title, i.Priority, i.Url }).ToList();
            return TabularResult.Ok([new TabularTable("intel_wire", [
                new("published_utc", ColumnType.DateTime), new("source", ColumnType.String), new("category", ColumnType.String),
                new("title", ColumnType.String), new("priority", ColumnType.String), new("url", ColumnType.String)
            ], rows, DateTimeOffset.UtcNow)]);
        }
        var cii = await intelEngine.GetCountryRiskAsync(ct);
        var ciiRows = cii.Countries.Select(c => new List<object?> { c.CountryCode, c.CountryName, c.Region, c.CompositeScore, c.Tier, c.OfacEntityCount }).ToList();
        return TabularResult.Ok([new TabularTable("cii", [
            new("country_code", ColumnType.String), new("country_name", ColumnType.String), new("region", ColumnType.String),
            new("composite_score", ColumnType.Number), new("tier", ColumnType.String), new("ofac_entities", ColumnType.Integer)
        ], ciiRows, DateTimeOffset.UtcNow)]);
    });

    catalog.AttachHandler("supply_chain", async (_, _, ct) =>
    {
        var board = await supplyEngine.GetMaritimeChokepointsAsync(ct);
        var rows = board.Chokepoints.Select(c => new List<object?> { c.Name, c.Status, c.OilFlowMbd, c.AnomalyPct, c.Transits7dAvg, c.AffectedTickers }).ToList();
        return TabularResult.Ok([new TabularTable("chokepoints", [
            new("name", ColumnType.String), new("status", ColumnType.String), new("oil_flow_mbd", ColumnType.Number),
            new("anomaly_pct", ColumnType.Number), new("transits_7d_avg", ColumnType.Number), new("affected_tickers", ColumnType.String)
        ], rows, DateTimeOffset.UtcNow)]);
    });

    catalog.AttachHandler("options_chain", async (_, args, ct) =>
    {
        if (!args.TryGetValue("symbol", out var sym) || string.IsNullOrWhiteSpace(sym))
            return TabularResult.Fail(new SourceError(SourceErrorKind.BadArgs, "symbol is required"));
        var res = await optionsEngine.AnalyzeChainAsync(sym, null, ct);
        var rows = new List<List<object?>>
        {
            new() { res.Symbol, res.SpotPrice, res.TotalNetGexMillions, res.ZeroGammaLevel, res.MaxPainStrike, res.PutCallVolumeRatio, res.Skew25DeltaPct }
        };
        return TabularResult.Ok([new TabularTable("options_summary", [
            new("symbol", ColumnType.String), new("spot", ColumnType.Number), new("net_gex_millions", ColumnType.Number),
            new("zero_gamma", ColumnType.Number), new("max_pain", ColumnType.Number),
            new("pc_ratio", ColumnType.Number), new("skew_25d_pct", ColumnType.Number)
        ], rows, DateTimeOffset.UtcNow)]);
    });
}

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

// Terminal SPA is served from gloom-dist at /
var gloomDistPath = Path.Combine(app.Environment.ContentRootPath, "gloom-dist");

var terminalContentTypes = new FileExtensionContentTypeProvider();
terminalContentTypes.Mappings[".webmanifest"] = "application/manifest+json";
terminalContentTypes.Mappings[".woff2"] = "font/woff2";
terminalContentTypes.Mappings[".woff"] = "font/woff";

// Serve FeenQR Gloom terminal bundle from gloom-dist (with pre-compressed .br/.gz + immutable caching)
if (Directory.Exists(gloomDistPath))
{
    var gloomContentTypes = terminalContentTypes;

    // Serve pre-compressed .br or .gz variants directly (zero runtime CPU overhead on Hetzner)
    app.Use(async (context, next) =>
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            var reqPath = context.Request.Path.Value ?? "";
            if (reqPath.StartsWith("/assets/", StringComparison.Ordinal) ||
                reqPath.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase))
            {
                var relPath = reqPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                var gloomRoot = Path.GetFullPath(gloomDistPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var fullPath = Path.GetFullPath(Path.Combine(gloomDistPath, relPath));
                if (fullPath.StartsWith(gloomRoot, StringComparison.Ordinal) &&
                    gloomContentTypes.TryGetContentType(fullPath, out var origContentType))
                {
                    var acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
                    string? encodedPath = null;
                    string? encodingName = null;
                    if (acceptEncoding.Contains("br", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath + ".br"))
                    {
                        encodedPath = fullPath + ".br";
                        encodingName = "br";
                    }
                    else if (acceptEncoding.Contains("gzip", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath + ".gz"))
                    {
                        encodedPath = fullPath + ".gz";
                        encodingName = "gzip";
                    }

                    if (encodedPath != null && encodingName != null)
                    {
                        var fi = new FileInfo(encodedPath);
                        context.Response.Headers.ContentEncoding = encodingName;
                        context.Response.Headers.Vary = "Accept-Encoding";
                        context.Response.ContentType = origContentType;
                        context.Response.ContentLength = fi.Length;
                        if (reqPath.StartsWith("/assets/", StringComparison.Ordinal))
                            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                        if (!HttpMethods.IsHead(context.Request.Method))
                            await context.Response.SendFileAsync(encodedPath);
                        return;
                    }
                }
            }
        }
        await next();
    });

    var gloomProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(gloomDistPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = gloomProvider });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = gloomProvider,
        ContentTypeProvider = gloomContentTypes,
        OnPrepareResponse = ctx =>
        {
            var p = ctx.Context.Request.Path.Value ?? "";
            if (p.StartsWith("/assets/", StringComparison.Ordinal) || p.StartsWith("/fonts/", StringComparison.Ordinal))
            {
                ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
            else if (p.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || p == "/")
            {
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            }
        }
    });
}

// Compress dynamic API JSON responses with Brotli/Gzip
app.UseResponseCompression();

// Configure static files with custom MIME types for Blazor WASM
app.UseBlazorFrameworkFiles();

var provider = new FileExtensionContentTypeProvider();
provider.Mappings[".dat"] = "application/octet-stream";
provider.Mappings[".wasm"] = "application/wasm";
provider.Mappings[".blat"] = "application/octet-stream";
provider.Mappings[".dll"] = "application/octet-stream";
provider.Mappings[".json"] = "application/json";
provider.Mappings[".woff2"] = "font/woff2";
provider.Mappings[".woff"] = "font/woff";

app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = provider,
    ServeUnknownFileTypes = true,
    DefaultContentType = "application/octet-stream"
});

// Serve uploaded PDFs
var uploadsPath = Path.Combine(Directory.GetCurrentDirectory(), "uploads");
Directory.CreateDirectory(uploadsPath);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(uploadsPath),
    RequestPath = "/uploads",
    ContentTypeProvider = provider
});

app.UseCors("AllowBlazorWasm");
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
app.UseRouting();

// Optional API-key auth middleware: when Auth:ApiKey is configured, require it on /api/*, /http-proxy, and /hubs/*
var configuredApiKey = app.Configuration["Auth:ApiKey"];
if (!string.IsNullOrWhiteSpace(configuredApiKey))
{
    var expectedKeyBytes = System.Text.Encoding.UTF8.GetBytes(configuredApiKey);
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value ?? "";
        bool isProtected = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/http-proxy", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase);
        bool isPublic = path.Equals("/api/health", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/site-mode", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/auth/get-session", StringComparison.OrdinalIgnoreCase);

        if (isProtected && !isPublic && !HttpMethods.IsOptions(context.Request.Method))
        {
            var supplied = context.Request.Headers["X-Api-Key"].ToString();
            if (string.IsNullOrEmpty(supplied))
            {
                var auth = context.Request.Headers.Authorization.ToString();
                if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    supplied = auth[7..].Trim();
            }
            var suppliedBytes = System.Text.Encoding.UTF8.GetBytes(supplied ?? "");
            if (suppliedBytes.Length != expectedKeyBytes.Length ||
                !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedKeyBytes))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" });
                return;
            }
        }
        await next();
    });
}

// API routes must come BEFORE the fallback
app.MapControllers();
app.MapHub<Server.Hubs.DataHubSignalR>("/hubs/datahub");

// FeenQR Cloud Stream WebSocket endpoint (keeps terminal stream connected and responds to heartbeats)
app.Map("/api/cloud/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
    var buffer = new byte[4096];
    var pongBytes = System.Text.Encoding.UTF8.GetBytes("{\"type\":\"pong\"}");

    try
    {
        while (webSocket.State == System.Net.WebSockets.WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
        {
            var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
            if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
            {
                await webSocket.CloseAsync(
                    System.Net.WebSockets.WebSocketCloseStatus.NormalClosure,
                    "Closed",
                    CancellationToken.None);
                break;
            }

            if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Text && result.Count > 0)
            {
                var msg = System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (msg.Contains("\"ping\"", StringComparison.OrdinalIgnoreCase))
                {
                    await webSocket.SendAsync(
                        new ArraySegment<byte>(pongBytes),
                        System.Net.WebSockets.WebSocketMessageType.Text,
                        endOfMessage: true,
                        cancellationToken: context.RequestAborted);
                }
            }
        }
    }
    catch (OperationCanceledException) { }
    catch (System.Net.WebSockets.WebSocketException) { }
});

// Never return HTML for unknown /api/* routes (prevents "Unexpected token '<'" in frontend)
app.Map("/api/{**slug}", () => Results.NotFound(new { error = "API endpoint not found" }));

// v2 escape hatch (/v2)
if (Directory.Exists(gloomDistPath))
{
    app.MapGet("/v2", async context =>
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(Path.Combine(gloomDistPath, "index.html"));
    });
}

// Serve FeenQR Blazor Research Studio pages (Video Synthesis, RAG Paper Chat, Stock Pitch, Quant Analysis, etc.)
var blazorRoutes = new[]
{
    "/research",
    "/ai-chat",
    "/dashboard",
    "/fundamental-analysis",
    "/technical-analysis",
    "/statistical-analysis",
    "/sentiment",
    "/portfolio",
    "/backtest-workbench",
    "/surface-analytics",
    "/derivatives",
    "/report-builder",
    "/market-pulse",
    "/risk-analysis",
    "/charts",
    "/data",
    "/news",
    "/symbol/{**slug}"
};
foreach (var route in blazorRoutes)
{
    app.MapFallbackToFile(route, "index.html");
}

// Fallback to the Terminal SPA (gloom-dist)
if (Directory.Exists(gloomDistPath))
{
    app.MapFallback(async context =>
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(Path.Combine(gloomDistPath, "index.html"));
    });
}
else
{
    app.MapFallbackToFile("index.html");
}

app.Run();

// ============ NewsPipelineService Configuration ============
// Note: This will be added to the DI section
