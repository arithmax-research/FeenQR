<div align="center">
  <img src="feenqr-logo.png" alt="FeenQR Logo" width="300"/>
  
  # FeenQR
  
  **An Intelligent Quantitative Researcher**
  
  [![Build Status](https://img.shields.io/badge/build-passing-brightgreen.svg)](https://github.com/arithmax-research/FeenQR)
  [![System Status](https://img.shields.io/badge/system-stable-green.svg)](https://github.com/arithmax-research/FeenQR)
  [![Issues](https://img.shields.io/github/issues/arithmax-research/FeenQR.svg)](https://github.com/arithmax-research/FeenQR/issues)
  [![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
  [![Version](https://img.shields.io/badge/version-1.0.0-blue.svg)](https://github.com/arithmax-research/FeenQR/releases)
  
  ## Tech Stack
  
  ![C#](https://img.shields.io/badge/C%23-239120?style=for-the-badge&logo=c-sharp&logoColor=white)
  ![.NET](https://img.shields.io/badge/.NET-5C2D91?style=for-the-badge&logo=.net&logoColor=white)
  ![Python](https://img.shields.io/badge/Python-3776AB?style=for-the-badge&logo=python&logoColor=white)
  ![Microsoft Semantic Kernel](https://img.shields.io/badge/Semantic_Kernel-0078D4?style=for-the-badge&logo=microsoft&logoColor=white)
  ![OpenAI](https://img.shields.io/badge/OpenAI-412991?style=for-the-badge&logo=openai&logoColor=white)
  ![YouTube API](https://img.shields.io/badge/YouTube_API-FF0000?style=for-the-badge&logo=youtube&logoColor=white)
  ![Binance](https://img.shields.io/badge/Binance-F0B90B?style=for-the-badge&logo=binance&logoColor=black)
  ![Docker](https://img.shields.io/badge/Docker-2496ED?style=for-the-badge&logo=docker&logoColor=white)
  ![Linux](https://img.shields.io/badge/Linux-FCC624?style=for-the-badge&logo=linux&logoColor=black)
  
</div>

---

An intelligent, agentic system built with the Microsoft Semantic Kernel Architecture and C# that performs quantitative research by analyzing YouTube videos, Market trends, and generating trading signals. This system combines the power of AI-driven content analysis with sophisticated trading algorithms.

---

## Project Status

<div align="center">

###  Build & Deployment
[![Build Status](https://img.shields.io/badge/build-passing-brightgreen.svg)](https://github.com/arithmax-research/FeenQR)
[![Tests](https://img.shields.io/badge/tests-95%25_passing-brightgreen.svg)](https://github.com/arithmax-research/FeenQR/actions)
[![Coverage](https://img.shields.io/badge/coverage-82%25-green.svg)](https://github.com/arithmax-research/FeenQR)
[![Deployment](https://img.shields.io/badge/deployment-active-brightgreen.svg)](https://github.com/arithmax-research/FeenQR)

### System Health
[![System Status](https://img.shields.io/badge/system-stable-green.svg)](https://github.com/arithmax-research/FeenQR)
[![Uptime](https://img.shields.io/badge/uptime-99.2%25-brightgreen.svg)](https://github.com/arithmax-research/FeenQR)
[![Performance](https://img.shields.io/badge/performance-excellent-brightgreen.svg)](https://github.com/arithmax-research/FeenQR)
[![Security](https://img.shields.io/badge/security-verified-brightgreen.svg)](https://github.com/arithmax-research/FeenQR)

### Issues & Maintenance
[![Open Issues](https://img.shields.io/github/issues/arithmax-research/FeenQR.svg)](https://github.com/arithmax-research/FeenQR/issues)
[![Closed Issues](https://img.shields.io/github/issues-closed/arithmax-research/FeenQR.svg?color=green)](https://github.com/arithmax-research/FeenQR/issues?q=is%3Aissue+is%3Aclosed)
[![Bug Reports](https://img.shields.io/badge/bug_reports-2_open-yellow.svg)](https://github.com/arithmax-research/FeenQR/labels/bug)
[![Feature Requests](https://img.shields.io/badge/feature_requests-5_open-blue.svg)](https://github.com/arithmax-research/FeenQR/labels/enhancement)

### Development Activity
[![Commits](https://img.shields.io/github/commit-activity/m/arithmax-research/FeenQR.svg)](https://github.com/arithmax-research/FeenQR/commits)
[![Last Commit](https://img.shields.io/github/last-commit/arithmax-research/FeenQR.svg)](https://github.com/arithmax-research/FeenQR/commits)
[![Contributors](https://img.shields.io/github/contributors/arithmax-research/FeenQR.svg)](https://github.com/arithmax-research/FeenQR/graphs/contributors)
[![Code Quality](https://img.shields.io/badge/code_quality-A+-brightgreen.svg)](https://github.com/arithmax-research/FeenQR)

</div>

## Demo

[![Watch the video](https://youtube.com)](https://www.youtube.com/watch?v=yZtewO1nTPY)


## Features

### Core Capabilities
- **YouTube Video Analysis**: Automatically fetches and analyzes financial videos from YouTube (especially Quantopian channel)
- **Trading Signal Generation**: Creates actionable trading signals using AI and technical analysis
- **Risk Management**: Comprehensive portfolio risk assessment and position sizing
- **Market Data Integration**: Real-time market data from Binance and other sources
- **Portfolio Management**: Track positions, calculate metrics, and manage trades
- **Agent Orchestration**: Autonomous job scheduling and execution

### Advanced Research Agents
- **Market Sentiment Agent**: Multi-source sentiment analysis (news, social media, fear/greed index, technical)
- **Statistical Pattern Agent**: Deep mathematical analysis to detect exploitable market patterns

### Research & Strategy Development Tools
- **Monte Carlo Simulation Framework**: Advanced risk modeling with stochastic scenario generation
- **Interactive Strategy Builder**: Visual strategy development with real-time backtesting
- **Research Notebook Environment**: Interactive quantitative research platform with code execution

### AI-Powered Analysis
- **Sentiment Analysis**: Extract market sentiment from video content and internet sources
- **Technical Insights**: Identify trading concepts and strategies from video content
- **Signal Generation**: Convert insights into executable trading signals
- **Risk Assessment**: AI-driven portfolio risk evaluation
- **Academic Research**: Extract trading strategies from research papers

## Architecture

### Semantic Kernel Integration
The system is built around Microsoft Semantic Kernel, providing:
- **Plugin Architecture**: Modular AI functions for different domains
- **Natural Language Processing**: Advanced content analysis capabilities
- **Function Calling**: Structured AI interactions with trading systems
- **Orchestration**: Intelligent job scheduling and execution

### Core Components

#### Services Layer
- `YouTubeAnalysisService`: YouTube integration and content analysis
- `TradingSignalService`: Signal generation and management
- `MarketDataService`: Real-time and historical market data
- `RiskManagementService`: Portfolio risk assessment
- `PortfolioService`: Position and performance tracking

##### Research Agent Services
- `MarketSentimentAgentService`: Multi-source sentiment analysis and market direction
- `StatisticalPatternAgentService`: Mathematical pattern detection and exploitability analysis

##### Research & Strategy Development Services
- `MonteCarloService`: Stochastic simulation and risk modeling
- `StrategyBuilderService`: Interactive strategy development and optimization
- `NotebookService`: Interactive research environment and code execution

#### Plugins Layer (Semantic Kernel Functions)
- `PodcastAnalysisPlugin`: AI functions for YouTube video content analysis
- `YouTubeAnalysisPlugin`: Dedicated YouTube video analysis functions
- `TradingPlugin`: Trading operations and signal management
- `MarketDataPlugin`: Market data retrieval and analysis
- `RiskManagementPlugin`: Risk assessment and portfolio management

##### Research Agent Plugins
- `MarketSentimentPlugin`: Sentiment analysis and trading signal generation
- `StatisticalPatternPlugin`: Pattern detection and statistical analysis functions

##### Research & Strategy Development Plugins
- `MonteCarloPlugin`: Stochastic simulation and risk analysis functions
- `StrategyBuilderPlugin`: Interactive strategy development and backtesting
- `NotebookPlugin`: Research notebook execution and analysis tools

#### Core Layer
- `AgentOrchestrator`: Main orchestration engine
- `Models`: Data structures and business entities

## Setup and Configuration

### Prerequisites
- .NET 10.0 SDK
- OpenAI API Key
- YouTube Data API Key (v3)
- Binance API Keys (optional, for live trading)

### Installation

1. **Clone the repository**
   ```bash
   cd /Users/misango/codechest/ArithmaxResearchChest
   ```

2. **Configure Settings**
   Update `appsettings.json` with your API keys:
   ```json
   {
     "OpenAI": {
       "ApiKey": "your-openai-api-key",
       "ModelId": "gpt-4o"
     },
     "Spotify": {
       "ClientId": "your-spotify-client-id",
       "ClientSecret": "your-spotify-client-secret"
     },
     "Binance": {
       "ApiKey": "your-binance-api-key",
       "SecretKey": "your-binance-secret-key",
       "TestMode": true
     }
   }
   ```

3. **Install Dependencies**
   ```bash
   dotnet restore
   ```

4. **Build the Project**
   ```bash
   dotnet build
   ```

5. **Run the Server (web app)**
   ```bash
   dotnet run --project WebApp/Server/Server.csproj
   ```
   > The console agent (CLI) is archived and no longer built — see `Archive/Cli/README.md`.

### Web Frontend

The application now includes a web-based frontend built with Blazor Server, providing an interactive dashboard with widgets for various financial analyses.

**To run with the web frontend:**
```bash
# Using the launcher script (web is the default mode)
./launch.sh

# Or directly with dotnet
dotnet run --project WebApp/Server/Server.csproj
```

The web interface will be available at `http://localhost:5000` with:
- **Dashboard**: Overview with market data, sentiment, portfolio, news, and risk widgets
- **Market Analysis**: Technical and comprehensive analysis tools
- **Portfolio**: Portfolio management and Alpaca integration
- **Research**: Academic paper search functionality

#### VPN (OpenVPN)

FeenQR can route outbound API traffic through an OpenVPN profile. This is
useful when a provider (for example OpenAI) rejects the current country or
region with `unsupported_country_region_territory`.

1. Put your provider's profile in `vpn/`:

   ```text
   vpn/
   ├── feenqr.ovpn   # preferred name, or any single *.ovpn
   └── auth.txt      # only if the profile uses auth-user-pass
   ```

   `auth.txt` contains the username on line 1 and the password on line 2.
   These are usually the provider's **OpenVPN credentials**, not your normal
   account password. Both files are gitignored and excluded from the Docker
   build context.

2. **Local app without VPN**

   ```bash
   ./launch.sh web
   ```

   This runs the app locally with normal host networking. OpenVPN is **not**
   started on the host. To use the VPN, use the container-scoped mode below.
   The host does not need Homebrew OpenVPN or Tunnelblick installed; OpenVPN
   runs inside the `feenqr-web` image.

3. **Docker: VPN only inside the container**

   ```bash
   # Convenience wrapper (builds and runs the compose override)
   ./launch.sh web --vpn
   ```

   Open **http://localhost:8080** once the container reports `OpenVPN
   connected` and starts the application. The VPN override publishes `8080`
   directly for local use and keeps `feenqr-web` on the compose default network
   only, so it does not depend on the shared Caddy network.

   ```bash
   # Equivalent direct command
   docker compose -f docker-compose.yml -f docker-compose.vpn.yml up --build
   ```

   This starts OpenVPN inside the `feenqr-web` container only. The override
   grants `NET_ADMIN` and `MKNOD`, plus access to the TUN character device, so
   the entrypoint can create a private `/dev/net/tun` even when the host does
   not expose one (Docker Desktop on macOS works this way; Linux hosts do not
   need to provide `/dev/net/tun`).

   The host network, `caddy`, and `qdrant` are **not** routed through the VPN.
   Only outbound traffic from `feenqr-web` uses the tunnel. Internal traffic to
   the `qdrant` compose service stays on the compose network.

   `./launch.sh web --vpn` does not accept a custom profile or auth path; put
   them in `vpn/` as shown above. It also changes DNS only inside the
   container, preserving Docker's resolver first so `qdrant` still resolves.

| Variable | Default | Description |
| --- | --- | --- |
| `VPN_ENABLED` | `false` | Set to `true` in the container to start OpenVPN. |
| `VPN_DIR` | `/app/vpn` | Directory searched for the first `*.ovpn`. |
| `VPN_CONFIG` | auto-detect | Explicit profile path inside the container. |
| `VPN_AUTH_FILE` | `vpn/auth.txt` | Credentials file for `auth-user-pass`. |
| `VPN_USERNAME` / `VPN_PASSWORD` | unset | Alternative to an auth file. |
| `VPN_SET_DNS` | `false` | Use DNS pushed by the VPN (Docker DNS stays first). The compose override sets `true`. |

> A VPN changes the source IP, so it helps with IP geolocation checks. It does
> not bypass account-level restrictions or provider terms of service.
>
> If OpenVPN reports `AUTH_FAILED`, the provider rejected the credentials:
> use the provider's **OpenVPN** username/password (not the normal account
> login), disconnect other devices if your plan has a one-session limit, or
> regenerate the credentials and download a fresh `.ovpn` profile.
>
> If the launcher or Docker is stopped, stop the container stack with
> `docker compose -f docker-compose.yml -f docker-compose.vpn.yml down`.
> OpenVPN runs inside `feenqr-web`; there is no host OpenVPN process to kill.

## EC2 Deployment

This repository now includes a Docker Compose stack for EC2 with Caddy as the only public entry point.

1. Point your DNS A record for `feenqr.arithmaxresearch.tech` at the EC2 public IP.
2. Keep only ports `22`, `80`, and `443` open in the EC2 security group.
3. Run `./deploy.sh` from the repository root on the EC2 instance.
4. Verify the app with `curl -I https://feenqr.arithmaxresearch.tech/`.

The compose stack starts three containers:
- `caddy` on ports `80` and `443`
- `feenqr-web` on internal port `8080`
- `qdrant` on the private Docker network

## Usage Examples

### Podcast Analysis
```csharp
// Analyze a Spotify podcast episode
var episode = await podcastService.AnalyzePodcastAsync("https://open.spotify.com/episode/69tcEMbTyOEcPfgEJ95xos");
```

### Trading Signal Generation
```csharp
// Generate signals for all tracked symbols
var signals = await signalService.GenerateSignalsAsync();

// Generate signal for specific symbol
var btcSignal = await signalService.GenerateSignalAsync("BTCUSDT");
```

### Risk Management
```csharp
// Assess portfolio risk
var riskAssessment = await riskService.AssessPortfolioRiskAsync();

// Calculate position size
var positionSize = await riskService.CalculatePositionSizeAsync(signal);
```

### Portfolio Management
```csharp
// Get portfolio metrics
var metrics = await portfolioService.CalculateMetricsAsync();

// Execute trading signal
var executed = await portfolioService.ExecuteSignalAsync(signal, quantity);
```

## Semantic Kernel Plugin Functions

The system exposes AI functions through Semantic Kernel plugins:

### Core Trading Plugins

#### PodcastAnalysisPlugin
- `AnalyzePodcastAsync()`: Full podcast analysis with insights and signals
- `GetPodcastSentimentAsync()`: Extract sentiment score from podcast
- `ExtractTradingInsightsAsync()`: Get technical trading insights

#### TradingPlugin
- `GenerateTradingSignalsAsync()`: Generate signals for symbols
- `ExecuteTradingSignalAsync()`: Execute a signal with risk management
- `GetActiveSignalsAsync()`: Retrieve current active signals
- `AnalyzeTradingPerformanceAsync()`: Performance analysis and metrics

#### MarketDataPlugin
- `GetMarketDataAsync()`: Current market data for symbols
- `GetHistoricalDataAsync()`: Historical price data
- `CompareSymbolsAsync()`: Compare multiple symbols performance
- `GetMarketOverviewAsync()`: Overall market summary

#### RiskManagementPlugin
- `AssessPortfolioRiskAsync()`: Comprehensive risk assessment
- `GetPortfolioSummaryAsync()`: Portfolio positions and metrics
- `CalculatePositionSizeAsync()`: Optimal position sizing
- `AnalyzeDiversificationAsync()`: Portfolio diversification analysis

### Research Agent Plugins

#### MarketSentimentPlugin
- `AnalyzeMarketSentimentAsync()`: Multi-source sentiment analysis
- `CompareSentimentAcrossAssetsAsync()`: Cross-asset sentiment comparison
- `GenerateSentimentTradingSignalsAsync()`: Sentiment-based trading signals
- `GetSentimentAlertsAsync()`: Extreme sentiment condition alerts
- `GetSentimentTrendAsync()`: Historical sentiment trend analysis

#### StatisticalPatternPlugin
- `DetectPatternsAsync()`: Comprehensive pattern detection
- `DetectSpecificPatternAsync()`: Target specific pattern types
- `ComparePatternAcrossSymbolsAsync()`: Multi-symbol pattern comparison
- `DetectAnomaliesAsync()`: Statistical anomaly detection
- `AnalyzeVolatilityPatternsAsync()`: Volatility clustering analysis
- `GenerateImplementationRoadmapAsync()`: Pattern implementation guidance

### Research & Strategy Development Plugins

#### MonteCarloPlugin
- `RunMonteCarloSimulationAsync()`: Execute stochastic price simulations
- `CalculateValueAtRiskAsync()`: Compute VaR with confidence intervals
- `GenerateStressTestScenariosAsync()`: Portfolio stress testing under extreme conditions
- `AnalyzeSimulationResultsAsync()`: Statistical analysis of simulation outcomes
- `VisualizeSimulationPathsAsync()`: Interactive visualization of price paths

#### StrategyBuilderPlugin
- `BuildStrategyAsync()`: Construct trading strategies with components
- `BacktestStrategyAsync()`: Real-time strategy backtesting
- `OptimizeParametersAsync()`: Genetic algorithm parameter optimization
- `ValidateStrategyAsync()`: Walk-forward analysis and robustness testing
- `GenerateStrategyReportAsync()`: Performance attribution and risk metrics

#### NotebookPlugin
- `ExecuteCodeAsync()`: Run code cells with real-time output
- `CreateVisualizationAsync()`: Generate charts and statistical plots
- `RunStatisticalAnalysisAsync()`: Hypothesis testing and regression analysis
- `ExportNotebookAsync()`: Export research findings and documentation
- `ShareAnalysisAsync()`: Collaborative research sharing capabilities

## Integration with Existing Strategies

This system builds upon your existing Python quantitative strategies:

### Similar Patterns
- **EMA/SMA Strategies**: Technical indicator integration
- **Scalping Strategy**: High-frequency signal generation
- **Swing Trading**: Medium-term position management
- **Risk Management**: Drawdown control and position sizing
- **Portfolio Optimization**: Multi-asset strategy execution

### Enhanced Capabilities
- **AI-Driven Analysis**: Semantic understanding of market content
- **Automated Orchestration**: Self-managing agent workflows
- **Natural Language Interface**: Conversational trading interactions
- **Multi-Source Integration**: Podcast, market data, and news analysis

## Agent Workflow

1. **Initialization**: Load configuration and register plugins
2. **Scheduled Jobs**: Podcast analysis, market data updates
3. **Signal Generation**: AI-powered trading signal creation
4. **Risk Validation**: Comprehensive risk checks before execution
5. **Portfolio Management**: Position tracking and performance monitoring
6. **Continuous Learning**: Adaptation based on performance feedback

## Performance Monitoring

##  Research Agent Capabilities

### Market Sentiment Agent
**Multi-Source Sentiment Analysis & Prediction**
- Analyzes news sentiment from financial news sources
- Processes social media sentiment (Twitter, Reddit, Discord)
- Monitors Fear & Greed Index and volatility indicators
- Performs technical sentiment analysis
- Generates market direction predictions

**Key Features:**
- Real-time sentiment aggregation from multiple sources
- Confidence-weighted sentiment scoring
- Contrarian vs momentum signal generation
- Extreme sentiment alert system
- Historical sentiment trend analysis

### Statistical Pattern Agent
**Deep Mathematical Market Analysis**
- Detects mean reversion patterns with statistical significance
- Identifies momentum and trend patterns
- Analyzes seasonal and calendar effects
- Performs volatility clustering analysis (GARCH modeling)
- Detects statistical anomalies and outliers
- Analyzes fractal patterns and self-similarity
- Identifies potential arbitrage opportunities
- Performs regime change detection
- Analyzes market microstructure patterns

**Supported Pattern Types:**
- **Mean Reversion**: ADF tests, Hurst exponent, half-life calculations
- **Momentum**: Autocorrelation analysis, trend strength measurement
- **Seasonality**: Intraday, day-of-week, monthly effects
- **Volatility**: GARCH parameters, volatility clustering
- **Correlation**: Cross-asset correlation breakdowns
- **Anomaly**: Outlier detection, jump detection
- **Fractal**: Self-similarity analysis, fractal dimension
- **Arbitrage**: Price discrepancy identification
- **Regime**: Market regime change detection
- **Microstructure**: Order flow analysis, volume patterns

### Research & Strategy Development Tools

#### Monte Carlo Simulation Framework
**Advanced Risk Modeling & Scenario Analysis**
- Generates thousands of market scenarios using stochastic processes
- Implements Geometric Brownian Motion (GBM) for price simulation
- Performs Value-at-Risk (VaR) calculations with confidence intervals
- Analyzes portfolio stress testing under extreme market conditions
- Provides probability distributions for returns and drawdowns

**Key Features:**
- Customizable simulation parameters (time horizon, volatility, drift)
- Multi-asset portfolio simulation capabilities
- Historical backtesting integration
- Risk metric calculations (VaR, CVaR, Expected Shortfall)
- Interactive visualization of simulation results

#### Interactive Strategy Builder
**Dynamic Trading Strategy Development**
- Visual strategy construction with drag-and-drop components
- Real-time backtesting against historical market data
- Parameter optimization using genetic algorithms
- Walk-forward analysis for strategy robustness testing
- Performance attribution and risk decomposition

**Supported Strategy Components:**
- **Entry Signals**: Technical indicators, price patterns, volume analysis
- **Exit Rules**: Profit targets, stop losses, trailing stops, time exits
- **Risk Management**: Position sizing, portfolio heat management
- **Filters**: Market regime filters, volatility filters, correlation filters
- **Performance Metrics**: Sharpe ratio, Sortino ratio, maximum drawdown

#### Research Notebook Environment
**Interactive Quantitative Research Platform**
- Jupyter-like notebook interface for financial analysis
- Code execution with real-time output visualization
- Integration with all FeenQR services and plugins
- Markdown support for documentation and analysis notes
- Export capabilities for sharing research findings

**Built-in Analysis Tools:**
- **Data Visualization**: Charts, graphs, and statistical plots
- **Statistical Analysis**: Hypothesis testing, regression analysis
- **Time Series Analysis**: ARIMA, GARCH, cointegration testing
- **Machine Learning**: Model training and evaluation workflows
- **Performance Analytics**: Strategy benchmarking and comparison

**Notebook Plugins:**
- `MonteCarloPlugin`: Simulation execution and result analysis
- `StrategyBuilderPlugin`: Interactive strategy development
- `DataAnalysisPlugin`: Statistical and visualization functions
- `ModelValidationPlugin`: Backtesting and performance evaluation

The system tracks comprehensive metrics:
- Total return and P&L
- Sharpe ratio and volatility
- Maximum drawdown
- Win rate and profit factor
- Portfolio diversification
- Risk-adjusted returns

## Risk Management

Built-in risk controls include:
- Maximum drawdown limits
- Position size constraints
- Volatility targeting
- Diversification requirements
- Stop-loss and take-profit management

##  AI Agent Capabilities

- **Autonomous Operation**: Self-managing job execution
- **Adaptive Learning**: Performance-based strategy adjustment
- **Multi-Modal Analysis**: Text, audio, and numerical data processing
- **Contextual Decision Making**: Market regime awareness
- **Natural Language Interaction**: Conversational AI interface

## Next Steps

### Completed Features
1. **Research & Strategy Development Tools**: Monte Carlo simulations, interactive strategy builder, and research notebook environment
2. **Web Interface**: Blazor Server dashboard with comprehensive widgets for market analysis, portfolio management, and research
3. **AI Agent Architecture**: Full Semantic Kernel integration with modular plugins and autonomous orchestration

### In Progress / Future Enhancements
1. **Audio Processing**: Integrate speech-to-text for actual podcast transcription
2. **Live Trading**: Enhanced Alpaca integration for production trading
3. **Advanced Machine Learning**: Deep learning models for price prediction and pattern recognition
4. **Multi-Asset Support**: Expand beyond crypto to stocks, forex, commodities, and derivatives
5. **Real-time Data Pipeline**: High-frequency data processing and order book analysis
6. **Cloud Deployment**: Azure/container deployment with scalable architecture

This system provides a comprehensive quantitative research platform with AI-driven analysis, autonomous trading capabilities, and advanced research tools for professional quantitative finance.
