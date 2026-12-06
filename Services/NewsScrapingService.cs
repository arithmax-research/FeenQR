using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services
{
    /// <summary>
    /// Service for scraping news articles using Python web scraping
    /// </summary>
    public class NewsScrapingService
    {
        private readonly ILogger<NewsScrapingService> _logger;
        private readonly string _pythonScriptPath;

        public NewsScrapingService(ILogger<NewsScrapingService> logger)
        {
            _logger = logger;
            // Use project root Scripts directory
            var projectRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "../../../.."));
            _pythonScriptPath = Path.Combine(projectRoot, "Scripts", "news_scraper.py");
        }

        public async Task<List<NewsArticle>> GetNewsArticlesAsync(string ticker, string source = "Yahoo Finance", int maxArticles = 10)
        {
            try
            {
                _logger.LogInformation($"Scraping real news articles for {ticker} from {source}");

                // Check if Python script exists
                if (File.Exists(_pythonScriptPath))
                {
                    // Try to scrape real news first
                    var scrapedArticles = await ExecutePythonScraperAsync(ticker, source, maxArticles);
                    
                    if (scrapedArticles.Count > 0)
                    {
                        _logger.LogInformation($"Successfully scraped {scrapedArticles.Count} real articles for {ticker}");
                        return scrapedArticles;
                    }
                }
                else
                {
                    _logger.LogDebug($"Python scraper not available at {_pythonScriptPath}, using fallback data");
                }
                
                // Never fabricate fake/synthetic news articles if live scraping yields nothing
                _logger.LogWarning($"No live news articles scraped for {ticker} from {source}");
                return new List<NewsArticle>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to get live news articles for {ticker}");
                return new List<NewsArticle>();
            }
        }

        private void EnsurePythonScriptExists()
        {
            var scriptsDir = Path.GetDirectoryName(_pythonScriptPath);
            if (!string.IsNullOrEmpty(scriptsDir) && !Directory.Exists(scriptsDir))
            {
                Directory.CreateDirectory(scriptsDir);
            }

            // The script should already exist in the Scripts folder
            if (!File.Exists(_pythonScriptPath))
            {
                _logger.LogWarning($"Python script not found at {_pythonScriptPath}");
                throw new FileNotFoundException($"News scraping script not found at {_pythonScriptPath}");
            }
        }

        private async Task<List<NewsArticle>> ExecutePythonScraperAsync(string ticker, string source, int maxArticles)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = $"\"{_pythonScriptPath}\" {ticker} --source \"{source}\" --max-articles {maxArticles}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = startInfo };
                process.Start();

                var output = await process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();

                await process.WaitForExitAsync();

                if (!string.IsNullOrWhiteSpace(error))
                {
                    _logger.LogInformation($"Python scraper output: {error}");
                }

                if (process.ExitCode != 0)
                {
                    _logger.LogError($"Python script failed with exit code {process.ExitCode}");
                    return new List<NewsArticle>();
                }

                if (string.IsNullOrWhiteSpace(output))
                {
                    _logger.LogWarning("Python script returned empty output");
                    return new List<NewsArticle>();
                }

                // Parse JSON output
                var scrapedArticles = JsonSerializer.Deserialize<List<ScrapedArticle>>(output) ?? new List<ScrapedArticle>();
                
                return scrapedArticles.Select(a => new NewsArticle
                {
                    Title = a.Title,
                    Content = a.Content,
                    Url = a.Url,
                    Source = source,
                    PublishedAt = DateTime.TryParse(a.ScrapedAt, out var date) ? date : DateTime.UtcNow,
                    Summary = TruncateContent(a.Content, 200)
                }).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to execute Python scraper");
                return new List<NewsArticle>();
            }
        }

        private string TruncateContent(string content, int maxLength)
        {
            if (string.IsNullOrEmpty(content) || content.Length <= maxLength)
                return content;

            var truncated = content.Substring(0, maxLength);
            var lastSpace = truncated.LastIndexOf(' ');
            
            return lastSpace > 0 ? truncated.Substring(0, lastSpace) + "..." : truncated + "...";
        }

        public async Task<bool> TestPythonEnvironmentAsync()
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = "-c \"import requests, bs4; print('Python dependencies available')\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = startInfo };
                process.Start();
                await process.WaitForExitAsync();

                return process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }
    }

    // Data models for the scraping service
    public class NewsArticle
    {
        public string Title { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public DateTime PublishedAt { get; set; }
    }

    internal class ScrapedArticle
    {
        public string Title { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string ScrapedAt { get; set; } = string.Empty;
    }
}