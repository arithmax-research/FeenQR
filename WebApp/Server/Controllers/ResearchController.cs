using Microsoft.AspNetCore.Mvc;
using QuantResearchAgent.Services;
using QuantResearchAgent.Core;
using System.Text;
using Microsoft.SemanticKernel;

namespace Server.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ResearchController : ControllerBase
    {
        private readonly ILogger<ResearchController> _logger;
        private readonly ConversationalResearchService _conversationalResearchService;
        private readonly FeenRAGenticService _feenRAGenticService;
        private readonly AcademicResearchService _academicResearchService;
        private readonly YouTubeAnalysisService _youtubeAnalysisService;
        private readonly ReportGenerationService _reportGenerationService;
        private readonly LinkedInScrapingService _linkedInScrapingService;
        private readonly PaperRAGService _paperRAGService;

        public ResearchController(
            ILogger<ResearchController> logger,
            ConversationalResearchService conversationalResearchService,
            FeenRAGenticService feenRAGenticService,
            AcademicResearchService academicResearchService,
            YouTubeAnalysisService youtubeAnalysisService,
            ReportGenerationService reportGenerationService,
            LinkedInScrapingService linkedInScrapingService,
            PaperRAGService paperRAGService)
        {
            _logger = logger;
            _conversationalResearchService = conversationalResearchService;
            _feenRAGenticService = feenRAGenticService;
            _academicResearchService = academicResearchService;
            _youtubeAnalysisService = youtubeAnalysisService;
            _reportGenerationService = reportGenerationService;
            _linkedInScrapingService = linkedInScrapingService;
            _paperRAGService = paperRAGService;
        }

        // Feen RAGentic Chat endpoint
        [HttpPost("feen-chat")]
        public async Task<IActionResult> FeenChat([FromBody] FeenChatRequest request)
        {
            try
            {
                var promptText = string.IsNullOrWhiteSpace(request.Message)
                    ? request.Query ?? string.Empty
                    : request.Message;
                var response = await _feenRAGenticService.ChatAsync(
                    promptText,
                    request.ModelProvider ?? "openai",
                    request.ConversationHistory
                );

                // Format the response with tools used section
                var formattedResponse = response.Message;
                
                if (response.ToolsUsed.Any())
                {
                    formattedResponse += "\n\n---\n\n### Tools & Data Sources Used:\n\n";
                    foreach (var tool in response.ToolsUsed)
                    {
                        var status = tool.Success ? "[SUCCESS]" : "[FAILED]";
                        formattedResponse += $"{status} **{tool.ToolName}** ({tool.ExecutionTime:F0}ms)\n";
                        if (!string.IsNullOrEmpty(tool.Reason))
                        {
                            formattedResponse += $"   *Reason:* {tool.Reason}\n";
                        }
                        formattedResponse += $"   *Result:* {tool.ResultSummary}\n\n";
                    }
                    
                    formattedResponse += $"\n**Model Used:** {response.ModelProvider.ToUpper()}\n";
                    formattedResponse += $"**Response Time:** {DateTime.UtcNow.Subtract(response.Timestamp).TotalSeconds:F2}s\n";
                }

                return Ok(new FeenChatResponse
                {
                    Message = formattedResponse,
                    ToolsUsed = response.ToolsUsed,
                    ModelProvider = response.ModelProvider,
                    Timestamp = response.Timestamp,
                    ConversationHistory = response.ConversationHistory
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in Feen chat");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        // AI Assistant endpoints
        [HttpPost("quick-research")]
        public async Task<IActionResult> QuickResearch([FromBody] ResearchRequest request)
        {
            try
            {
                var result = await _conversationalResearchService.ExecuteResearchQueryAsync(request.Query);
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "quick-research"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in quick research");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("research-llm")]
        public async Task<IActionResult> ResearchLLM([FromBody] ResearchRequest request)
        {
            try
            {
                var result = await _conversationalResearchService.ExecuteResearchQueryAsync(request.Query);
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "research-llm"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in research LLM");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("research-query")]
        public async Task<IActionResult> ResearchQuery([FromBody] ResearchRequest request)
        {
            try
            {
                var result = await _conversationalResearchService.ExecuteResearchQueryAsync(request.Query);
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "research-query"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in research query");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        // Video Analysis endpoints
        [HttpPost("analyze-video")]
        public async Task<IActionResult> AnalyzeVideo([FromBody] VideoAnalysisRequest request)
        {
            try
            {
                _logger.LogInformation("Starting video analysis for: {VideoUrl}", request.VideoUrl);
                var podcastResult = await _youtubeAnalysisService.AnalyzeVideoAsync(request.VideoUrl);
                
                // Extract URLs from insights and signals
                var allText = string.Join(" ", podcastResult.TechnicalInsights.Concat(podcastResult.TradingSignals));
                var urlPattern = @"https?://[^\s]+";
                var urls = System.Text.RegularExpressions.Regex.Matches(allText, urlPattern)
                    .Select(m => m.Value)
                    .Distinct()
                    .ToList();

                var result = $"Video: {podcastResult.Name}\n" +
                           $"Description: {podcastResult.Description}\n" +
                           $"Published: {podcastResult.PublishedDate:yyyy-MM-dd}\n" +
                           $"Sentiment: {podcastResult.SentimentScore:F2}\n\n" +
                           $"Technical Insights:\n{string.Join("\n", podcastResult.TechnicalInsights)}\n\n" +
                           $"Trading Signals:\n{string.Join("\n", podcastResult.TradingSignals)}";

                // Append links at the end if found
                if (urls.Any())
                {
                    result += $"\n\n===== LINKS FOUND IN ANALYSIS =====\n";
                    result += $"The following URLs were discovered during analysis:\n\n";
                    result += string.Join("\n", urls.Select((url, i) => $"{i + 1}. {url}"));
                    result += $"\n\nTip: You can parse these URLs for deeper analysis using our URL analyzer feature.";
                }
                
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "video-analysis"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error analyzing video");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpGet("quantopian-videos")]
        public async Task<IActionResult> GetQuantopianVideos()
        {
            try
            {
                var videos = await _youtubeAnalysisService.GetLatestQuantopianVideosAsync(20);
                var result = $"Found {videos.Count} Quantopian videos:\n\n{string.Join("\n", videos)}";
                
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "quantopian-videos"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting Quantopian videos");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpGet("test-captions")]
        public async Task<IActionResult> TestCaptions([FromQuery] string videoUrl)
        {
            try
            {
                var transcript = await _youtubeAnalysisService.GetVideoTranscriptAsync(videoUrl);
                
                return Ok(new ResearchResponse
                {
                    Result = $"Transcript Length: {transcript.Length} characters\n\n" +
                           $"Preview (first 500 chars):\n{transcript.Substring(0, Math.Min(500, transcript.Length))}\n\n" +
                           $"Full Transcript:\n{transcript}",
                    Timestamp = DateTime.UtcNow,
                    Type = "caption-test"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error testing captions");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("search-finance-videos")]
        public async Task<IActionResult> SearchFinanceVideos([FromBody] VideoSearchRequest request)
        {
            try
            {
                var videos = await _youtubeAnalysisService.SearchFinanceVideosAsync(request.Query, request.MaxResults);
                
                var result = $"Found {videos.Count} finance videos:\n\n";
                result += "═══════════════════════════════════════════════════════════════\n\n";
                
                for (int i = 0; i < videos.Count; i++)
                {
                    var video = videos[i];
                    result += $"VIDEO {i + 1}:\n";
                    result += $"Title: {video.Title}\n";
                    result += $"Link:  {video.Url}\n";
                    result += $"Description: {video.Snippet}\n";
                    result += "\n───────────────────────────────────────────────────────────────\n\n";
                }
                
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "finance-video-search"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error searching finance videos");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        // LinkedIn Scraper endpoint
        [HttpPost("linkedin-scrape")]
        public async Task<IActionResult> ScrapeLinkedInPosts([FromBody] LinkedInScrapeRequest request)
        {
            try
            {
                { var __e = await global::Server.Services.OutboundUrlGuard.ValidatePublicUrlAsync(request.Url); if (__e != null) return BadRequest(new { error = __e }); }
                var posts = await _linkedInScrapingService.ScrapePostsAsync(request.Url);
                return Ok(posts);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error scraping LinkedIn posts from {Url}", request.Url);
                return StatusCode(500, new { error = ex.Message });
            }
        }

        // RAG Chat endpoints
        [HttpPost("load-paper")]
        public async Task<IActionResult> LoadPaper([FromBody] LoadPaperRequest request)
        {
            try
            {
                { var __e = await global::Server.Services.OutboundUrlGuard.ValidatePublicUrlAsync(request.Url); if (__e != null) return BadRequest(new { error = __e }); }
                var collectionName = await _paperRAGService.LoadPaperForChatAsync(request.Url);
                if (string.IsNullOrEmpty(collectionName))
                {
                    return BadRequest(new { error = "Failed to load paper" });
                }
                
                var paper = _paperRAGService.GetPaper(collectionName);
                return Ok(new { 
                    collectionName, 
                    title = paper?.PaperTitle ?? "Academic Paper",
                    pdfUrl = request.Url,
                    chunkCount = paper?.ChunkCount ?? 0
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading paper from {Url}", request.Url);
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("upload-paper")]
        [RequestFormLimits(MultipartBodyLengthLimit = 104857600)]
        [RequestSizeLimit(104857600)]
        public async Task<IActionResult> UploadPaper(IFormFile file)
        {
            try
            {
                if (file == null || file.Length == 0)
                {
                    return BadRequest(new { error = "No file uploaded" });
                }

                if (!file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest(new { error = "Only PDF files are supported" });
                }

                // Save the uploaded file temporarily
                var uploadsDir = Path.Combine(Directory.GetCurrentDirectory(), "uploads");
                Directory.CreateDirectory(uploadsDir);
                
                var __safe = new string(Path.GetFileName(file.FileName).Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_').ToArray());
                if (!__safe.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return BadRequest(new { error = "Only PDF files are supported" });
                using (var __s = file.OpenReadStream())
                {
                    var __m = new byte[5];
                    var __n = await __s.ReadAsync(__m, 0, 5);
                    if (__n < 5 || System.Text.Encoding.ASCII.GetString(__m) != "%PDF-") return BadRequest(new { error = "File is not a valid PDF" });
                }
                var fileName = $"{Guid.NewGuid()}_{__safe}";
                var filePath = Path.Combine(uploadsDir, fileName);

                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                // Load the paper from the saved file
                var collectionName = await _paperRAGService.LoadPaperFromFileAsync(filePath);
                if (string.IsNullOrEmpty(collectionName))
                {
                    return BadRequest(new { error = "Failed to process PDF" });
                }

                var paper = _paperRAGService.GetPaper(collectionName);
                
                // Return URL for PDF viewing
                var pdfUrl = $"/uploads/{fileName}";
                
                return Ok(new { 
                    collectionName, 
                    title = paper?.PaperTitle ?? file.FileName,
                    pdfUrl,
                    chunkCount = paper?.ChunkCount ?? 0
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error uploading paper");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("ask-question")]
        public async Task<IActionResult> AskQuestion([FromBody] AskQuestionRequest request)
        {
            try
            {
                var answer = await _paperRAGService.AskQuestionAsync(request.CollectionName, request.Question);
                return Ok(new { answer });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error answering question for collection {Collection}", request.CollectionName);
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("clear-papers")]
        public async Task<IActionResult> ClearPapers()
        {
            try
            {
                await _paperRAGService.ClearAllPapersAsync();
                return Ok(new { message = "All papers cleared successfully" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error clearing papers");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        // Academic Papers endpoints
        [HttpPost("research-papers")]
        public async Task<IActionResult> SearchResearchPapers([FromBody] PaperSearchRequest request)
        {
            try
            {
                // Use literature review generation as a proxy for paper search
                var literatureReview = await _academicResearchService.GenerateLiteratureReviewAsync(request.Query, request.MaxResults);
                
                var result = $"ACADEMIC PAPERS SEARCH: {literatureReview.Topic.ToUpper()}\n";
                result += "═══════════════════════════════════════════════════════════════\n\n";
                result += $"Papers analyzed: {literatureReview.PaperAnalyses.Count}\n\n";
                
                if (literatureReview.PaperAnalyses.Any())
                {
                    result += "KEY FINDINGS:\n\n";
                    for (int i = 0; i < Math.Min(10, literatureReview.PaperAnalyses.Count); i++)
                    {
                        var paper = literatureReview.PaperAnalyses[i];
                        result += $"{i + 1}. {paper.PaperTitle}\n";
                        if (!string.IsNullOrWhiteSpace(paper.KeyFindings))
                        {
                            result += $"   Key Findings: {paper.KeyFindings}\n";
                        }
                        result += "\n───────────────────────────────────────────────────────────────\n\n";
                    }
                }
                
                if (!string.IsNullOrWhiteSpace(literatureReview.Synthesis))
                {
                    result += $"\n\nSYNTHESIS:\n{literatureReview.Synthesis}";
                }
                
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "paper-search"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error searching research papers");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("analyze-paper")]
        public async Task<IActionResult> AnalyzePaper([FromBody] PaperAnalysisRequest request)
        {
            try
            {
                { var __e = await global::Server.Services.OutboundUrlGuard.ValidatePublicUrlAsync(request.PaperUrl); if (__e != null) return BadRequest(new { error = __e }); }
                var strategy = await _academicResearchService.ExtractStrategyFromPaperAsync(request.PaperUrl, "Strategy Analysis");
                var result = $"Paper Strategy Analysis\n\n" +
                           $"Strategy: {strategy.Name}\n" +
                           $"Description: {strategy.Description}\n\n" +
                           $"Implementation:\n{strategy.Implementation}";
                
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "paper-analysis"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error analyzing paper");
                return StatusCode(500, new { error = ex.Message });
            }
        }
        [HttpPost("quick-insights")]
        public async Task<IActionResult> GetQuickInsights([FromBody] QuickInsightsRequest request)
        {
            try
            {
                { var __e = await global::Server.Services.OutboundUrlGuard.ValidatePublicUrlAsync(request.Url); if (__e != null) return BadRequest(new { error = __e }); }
                if (string.IsNullOrWhiteSpace(request.Url))
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "Paper URL is required",
                        Timestamp = DateTime.UtcNow,
                        Type = "quick-insights"
                    });
                }

                _logger.LogInformation("Getting quick insights for paper: {Url}", request.Url);

                // Get quick insights from paper (lighter analysis)
                var insights = await _academicResearchService.GetQuickInsightsAsync(
                    request.Url,
                    request.Title ?? "Research Paper"
                );

                var result = $"QUICK INSIGHTS: {request.Title ?? "Research Paper"}\n";
                result += "═══════════════════════════════════════════════════════════════\n\n";
                result += $"Source: {request.Url}\n\n";
                result += insights;
                result += $"\n\nGenerated: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC\n";

                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "quick-insights"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting quick insights for {Url}", request.Url);
                return Ok(new ResearchResponse
                {
                    Result = $"Error getting insights: {ex.Message}\n\nThis could be due to:\n- PDF download failed\n- Paper is behind paywall\n- Network timeout\n- PDF is scanned/image-based",
                    Timestamp = DateTime.UtcNow,
                    Type = "quick-insights"
                });
            }
        }

        [HttpPost("deep-analyze-paper")]
        public async Task<IActionResult> DeepAnalyzePaper([FromBody] DeepAnalyzeRequest request)
        {
            try
            {
                { var __e = await global::Server.Services.OutboundUrlGuard.ValidatePublicUrlAsync(request.Url); if (__e != null) return BadRequest(new { error = __e }); }
                if (string.IsNullOrWhiteSpace(request.Url))
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "Paper URL is required",
                        Timestamp = DateTime.UtcNow,
                        Type = "deep-analysis"
                    });
                }

                _logger.LogInformation("Deep analyzing paper: {Url}", request.Url);

                // Extract strategy from paper URL (downloads PDF and analyzes)
                var strategy = await _academicResearchService.ExtractStrategyFromPaperAsync(
                    request.Url,
                    request.StrategyName ?? "Extracted Strategy"
                );

                var result = $"DEEP ANALYSIS: {request.Title ?? "Research Paper"}\n";
                result += "═══════════════════════════════════════════════════════════════\n\n";
                result += $"Source: {request.Url}\n\n";
                result += $"Strategy Name: {strategy.Name}\n\n";
                result += $"Description: {strategy.Description}\n\n";
                result += "IMPLEMENTATION:\n";
                result += "───────────────────────────────────────────────────────────────\n";
                result += $"{strategy.Implementation}\n\n";
                result += $"Analyzed: {strategy.ExtractionDate:yyyy-MM-dd HH:mm:ss} UTC\n";

                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "deep-analysis"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in deep paper analysis for {Url}", request.Url);
                return Ok(new ResearchResponse
                {
                    Result = $"Error analyzing paper: {ex.Message}\n\nThis could be due to:\n- PDF download failed\n- Paper is behind paywall\n- Network timeout\n- PDF is scanned/image-based",
                    Timestamp = DateTime.UtcNow,
                    Type = "deep-analysis"
                });
            }
        }

        [HttpPost("analyze-pdf-quick")]
        [RequestFormLimits(MultipartBodyLengthLimit = 104857600)]
        [RequestSizeLimit(104857600)]
        public async Task<IActionResult> AnalyzePdfQuick(IFormFile file)
        {
            try
            {
                if (file == null || file.Length == 0)
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "No file uploaded",
                        Timestamp = DateTime.UtcNow,
                        Type = "pdf-quick-insights"
                    });
                }

                if (!file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "Only PDF files are supported",
                        Timestamp = DateTime.UtcNow,
                        Type = "pdf-quick-insights"
                    });
                }

                // Read PDF content
                using var memoryStream = new MemoryStream();
                await file.CopyToAsync(memoryStream);
                var pdfBytes = memoryStream.ToArray();

                // Extract text from PDF using PdfPig
                string pdfText;
                using (var document = UglyToad.PdfPig.PdfDocument.Open(pdfBytes))
                {
                    var textBuilder = new StringBuilder();
                    // Only read first 10 pages for quick insights
                    var pagesToRead = Math.Min(10, document.NumberOfPages);
                    for (int i = 1; i <= pagesToRead; i++)
                    {
                        var page = document.GetPage(i);
                        textBuilder.AppendLine($"\n--- Page {page.Number} ---");
                        textBuilder.AppendLine(page.Text);
                    }
                    pdfText = textBuilder.ToString();
                }

                if (string.IsNullOrWhiteSpace(pdfText))
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "Could not extract text from PDF. The file might be scanned/image-based.",
                        Timestamp = DateTime.UtcNow,
                        Type = "pdf-quick-insights"
                    });
                }

                // Limit to 6000 chars for quick analysis
                var limitedText = pdfText.Substring(0, Math.Min(6000, pdfText.Length));

                // Get quick insights using AI
                var prompt = $@"
Analyze this research paper and provide concise insights:

Paper: {file.FileName}

Content Preview:
{limitedText}

Provide:
1. MAIN FINDINGS (2-3 key takeaways)
2. METHODOLOGY (brief overview of approach)
3. KEY RESULTS (important metrics, outcomes)
4. PRACTICAL APPLICATIONS (how this can be used)
5. LIMITATIONS (if mentioned)

Keep it concise and actionable. Focus on what's useful for quantitative research.";

                var kernel = HttpContext.RequestServices.GetRequiredService<Kernel>();
                var insights = await kernel.InvokePromptAsync(prompt);

                var result = $"QUICK INSIGHTS: {file.FileName}\n";
                result += "═══════════════════════════════════════════════════════════════\n\n";
                result += insights.ToString();
                result += $"\n\nGenerated: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC\n";

                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "pdf-quick-insights"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting quick insights from PDF");
                return Ok(new ResearchResponse
                {
                    Result = $"Error analyzing PDF: {ex.Message}",
                    Timestamp = DateTime.UtcNow,
                    Type = "pdf-quick-insights"
                });
            }
        }

        [HttpPost("analyze-pdf")]
        [RequestFormLimits(MultipartBodyLengthLimit = 104857600)]
        [RequestSizeLimit(104857600)]
        public async Task<IActionResult> AnalyzePdf(IFormFile file)
        {
            try
            {
                if (file == null || file.Length == 0)
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "No file uploaded",
                        Timestamp = DateTime.UtcNow,
                        Type = "pdf-analysis"
                    });
                }

                if (!file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "Only PDF files are supported",
                        Timestamp = DateTime.UtcNow,
                        Type = "pdf-analysis"
                    });
                }

                // Read PDF content
                using var memoryStream = new MemoryStream();
                await file.CopyToAsync(memoryStream);
                var pdfBytes = memoryStream.ToArray();

                // Extract text from PDF using PdfPig
                string pdfText;
                using (var document = UglyToad.PdfPig.PdfDocument.Open(pdfBytes))
                {
                    var textBuilder = new StringBuilder();
                    foreach (var page in document.GetPages())
                    {
                        textBuilder.AppendLine($"\n--- Page {page.Number} ---");
                        textBuilder.AppendLine(page.Text);
                    }
                    pdfText = textBuilder.ToString();
                }

                if (string.IsNullOrWhiteSpace(pdfText))
                {
                    return Ok(new ResearchResponse
                    {
                        Result = "Could not extract text from PDF. The file might be scanned/image-based.",
                        Timestamp = DateTime.UtcNow,
                        Type = "pdf-analysis"
                    });
                }

                // Analyze with AI using AcademicResearchService
                var strategy = await _academicResearchService.ExtractStrategyFromPaperAsync(
                    file.FileName, // Use filename as identifier
                    file.FileName.Replace(".pdf", ""),
                    pdfText // Pass extracted text directly
                );

                var result = $"PAPER ANALYSIS: {file.FileName}\n";
                result += "═══════════════════════════════════════════════════════════════\n\n";
                result += $"Strategy: {strategy.Name}\n\n";
                result += $"Description: {strategy.Description}\n\n";
                result += $"Implementation:\n{strategy.Implementation}\n\n";
                result += $"Extracted: {strategy.ExtractionDate}\n";

                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "pdf-analysis"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error analyzing PDF");
                return Ok(new ResearchResponse
                {
                    Result = $"Error analyzing PDF: {ex.Message}",
                    Timestamp = DateTime.UtcNow,
                    Type = "pdf-analysis"
                });
            }
        }
        [HttpPost("research-synthesis")]
        public async Task<IActionResult> ResearchSynthesis([FromBody] SynthesisRequest request)
        {
            try
            {
                _logger.LogInformation("Research synthesis requested for topic: {Topic}", request.Topic);
                
                var network = await _academicResearchService.BuildCitationNetworkAsync(request.Topic, request.MaxPapers);
                
                var result = $"CITATION NETWORK ANALYSIS: {network.Topic.ToUpper()}\n";
                result += "═══════════════════════════════════════════════════════════════\n\n";
                result += $"Papers analyzed: {network.Papers.Count}\n\n";
                
                if (network.Papers.Any())
                {
                    result += "CENTRAL PAPERS:\n\n";
                    for (int i = 0; i < Math.Min(10, network.Papers.Count); i++)
                    {
                        var paper = network.Papers[i];
                        result += $"{i + 1}. {paper.Title}\n";
                        if (paper.Authors.Any())
                        {
                            result += $"   Authors: {string.Join(", ", paper.Authors)}\n";
                        }
                        if (paper.PublicationYear > 0)
                        {
                            result += $"   Year: {paper.PublicationYear}\n";
                        }
                        if (!string.IsNullOrWhiteSpace(paper.Journal))
                        {
                            result += $"   Journal: {paper.Journal}\n";
                        }
                        result += "\n───────────────────────────────────────────────────────────────\n\n";
                    }
                }
                else
                {
                    result += "No papers found. This may be due to:\n";
                    result += "- API quota limits\n";
                    result += "- Network connectivity issues\n";
                    result += "- Topic too specific or no matching papers\n\n";
                    result += "Try a broader topic or check API configurations.\n";
                }
                
                _logger.LogInformation("Research synthesis completed for topic: {Topic} with {Count} papers", request.Topic, network.Papers.Count);
                
                return Ok(new ResearchResponse
                {
                    Result = result,
                    Timestamp = DateTime.UtcNow,
                    Type = "research-synthesis"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error synthesizing research for topic: {Topic}", request.Topic);
                return Ok(new ResearchResponse
                {
                    Result = $"Error synthesizing research for topic '{request.Topic}':\n\n{ex.Message}\n\nPlease check:\n- API keys and quotas\n- Network connectivity\n- Server logs for detailed error information",
                    Timestamp = DateTime.UtcNow,
                    Type = "research-synthesis-error"
                });
            }
        }

        // Research Reports endpoints
        [HttpPost("research-report")]
        public async Task<IActionResult> GenerateResearchReport([FromBody] ReportRequest request)
        {
            try
            {
                var reportType = request.ReportType.ToLower() == "technical" 
                    ? ReportType.TechnicalAnalysis 
                    : request.ReportType.ToLower() == "earnings"
                    ? ReportType.EarningsAnalysis
                    : ReportType.StockAnalysis;
                    
                var report = await _reportGenerationService.GenerateComprehensiveReportAsync(request.Symbol, reportType);
                
                return Ok(new ResearchResponse
                {
                    Result = report.MarkdownContent,
                    Timestamp = DateTime.UtcNow,
                    Type = "research-report"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error generating research report");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpGet("report-library")]
        public IActionResult GetReportLibrary()
        {
            try
            {
                // Get list of generated reports from disk
                var reportsPath = Path.Combine(Directory.GetCurrentDirectory(), "Reports");
                if (!Directory.Exists(reportsPath))
                {
                    return Ok(new { reports = new List<object>() });
                }

                var reports = Directory.GetFiles(reportsPath)
                    .Select(f => new
                    {
                        Name = Path.GetFileName(f),
                        Path = f,
                        Created = System.IO.File.GetCreationTime(f),
                        Size = new FileInfo(f).Length
                    })
                    .OrderByDescending(r => r.Created)
                    .ToList();

                return Ok(new { reports });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting report library");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        // Video Analysis Endpoints
        [HttpPost("load-video-transcript")]
        public async Task<IActionResult> LoadVideoTranscript([FromBody] LoadVideoRequest request)
        {
            try
            {
                var transcript = await _youtubeAnalysisService.GetVideoTranscriptAsync(request.VideoUrl);
                var videoId = ExtractVideoId(request.VideoUrl);
                var metadata = await _youtubeAnalysisService.GetVideoMetadataAsync(videoId);

                if (string.IsNullOrWhiteSpace(transcript) ||
                    transcript.StartsWith("No captions/transcript available", StringComparison.OrdinalIgnoreCase) ||
                    transcript.StartsWith("Error fetching transcript", StringComparison.OrdinalIgnoreCase))
                {
                    return StatusCode(422, new { error = transcript, videoId, title = metadata.Name ?? "Unknown" });
                }

                return Ok(new
                {
                    VideoId = videoId,
                    Title = metadata.Name ?? "Unknown",
                    Transcript = transcript,
                    TranscriptLength = transcript.Length
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading video transcript");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("analyze-video-content")]
        public async Task<IActionResult> AnalyzeVideoContent([FromBody] AnalyzeVideoContentRequest request)
        {
            try
            {
                var combinedTranscript = string.Join("\n\n═══════════════════════\n\n", 
                    request.Videos.Select(v => $"Video: {v.Title}\n\n{v.Transcript}"));

                var videoTitles = string.Join(" ", request.Videos.Select(v => v.Title).Where(t => !string.IsNullOrWhiteSpace(t))).Trim();
                var liveGrounding = !string.IsNullOrWhiteSpace(videoTitles)
                    ? await _feenRAGenticService.FetchLiveEntityGroundingAsync($"{videoTitles} stock ticker market news")
                    : string.Empty;

                var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
                var prompt = $@"Current UTC Date: {today}
Analyze the following video transcript(s) and provide comprehensive trading signals and market insights.

{(string.IsNullOrWhiteSpace(liveGrounding) ? "" : $"[LIVE MARKET & ENTITY VERIFICATION ({today})]:\n{liveGrounding}\n\n")}[VIDEO TRANSCRIPT(S)]:
{combinedTranscript}

IMPORTANT:
- Cite specific quotes from the transcript in ""quotation marks"" to support your analysis.
- Today is {today}. NEVER assert from outdated model memory that any company mentioned is ""privately held"" or ""not publicly traded"" — rely ONLY on the live verification block above or live tool lookups for current listing/ticker status.

Please provide:
1. **Key Trading Signals**: Specific actionable signals (bullish/bearish) with reasoning - CITE DIRECT QUOTES from the transcript
2. **Market Sentiment**: Overall market sentiment from the content - Include specific quotes that reveal sentiment
3. **Risk Factors**: Important risks or concerns mentioned - Quote the speaker's exact words
4. **Time Horizon**: Short-term vs long-term implications
5. **Asset Classes & Tickers**: Which markets, sectors, suppliers, and listed tickers are implicated (cross-checked against live data)
6. **Key Quotes**: Extract 5-7 important quotes that reveal market outlook, milestones, policy changes, or trading opportunities
7. **Key Insights**: Most important takeaways for traders

Format your response in clear sections with bullet points. Always include relevant quotes to support your analysis.";

                var result = await _feenRAGenticService.ChatAsync(prompt, "openai", new List<QuantResearchAgent.Services.FeenRAGenticService.ConversationMessage>());
                
                return Ok(new
                {
                    Analysis = result.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error analyzing video content");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("video-chat")]
        public async Task<IActionResult> VideoChat([FromBody] VideoChatRequest request)
        {
            try
            {
                var combinedTranscript = string.Join("\n\n═══════════════════════\n\n", 
                    request.Videos.Select(v => $"Video: {v.Title}\n\n{v.Transcript}"));

                var conversationContext = request.ConversationHistory.Any() 
                    ? $"\n\nPrevious questions: {string.Join(", ", request.ConversationHistory)}"
                    : "";

                var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
                var liveGrounding = !string.IsNullOrWhiteSpace(request.Question)
                    ? await _feenRAGenticService.FetchLiveEntityGroundingAsync(request.Question)
                    : string.Empty;

                var prompt = $@"Current UTC Date: {today}
You are a professional trading analyst with expertise in financial markets, technical analysis, and trading strategies.
NEVER rely on outdated training memory for whether a company is private or publicly traded, IPO status, or current market prices — use ONLY the live verification data below and live tool results.

{(string.IsNullOrWhiteSpace(liveGrounding) ? "" : $"[LIVE MARKET & ENTITY VERIFICATION ({today})]:\n{liveGrounding}\n\n")}Based on the following video content, answer the user's question:

{combinedTranscript}

{conversationContext}

User Question: {request.Question}

Provide a clear, actionable answer that:
- Addresses the specific question directly
- References relevant parts of the video content
- Includes specific trading signals or insights when applicable
- Uses proper formatting (bullet points, sections, etc.)
- Maintains professional trading terminology

Answer:";

                var result = await _feenRAGenticService.ChatAsync(prompt, "openai", new List<QuantResearchAgent.Services.FeenRAGenticService.ConversationMessage>());
                
                return Ok(new
                {
                    Answer = result.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in video chat");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        [HttpPost("upload-video-pdf")]
        [RequestFormLimits(MultipartBodyLengthLimit = 104857600)]
        [RequestSizeLimit(104857600)]
        public async Task<IActionResult> UploadVideoPdf(IFormFile file)
        {
            try
            {
                if (file == null || file.Length == 0)
                {
                    return BadRequest(new { error = "No file uploaded" });
                }

                using var memoryStream = new MemoryStream();
                await file.CopyToAsync(memoryStream);
                memoryStream.Position = 0;

                // Extract text from PDF using iTextSharp or similar
                var content = await ExtractPdfText(memoryStream);

                return Ok(new
                {
                    Content = content,
                    FileName = file.FileName
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error uploading PDF");
                return StatusCode(500, new { error = ex.Message });
            }
        }

        private string ExtractVideoId(string url)
        {
            // Extract video ID from YouTube URL
            var patterns = new[]
            {
                @"(?:youtube\.com\/watch\?v=|youtu\.be\/|youtube\.com\/embed\/)([^&\?\s]+)",
                @"^([a-zA-Z0-9_-]{11})$" // Direct ID
            };

            foreach (var pattern in patterns)
            {
                var match = System.Text.RegularExpressions.Regex.Match(url, pattern);
                if (match.Success && match.Groups.Count > 1)
                {
                    return match.Groups[1].Value;
                }
            }

            return url; // Return as-is if no pattern matches
        }

        private Task<string> ExtractPdfText(Stream pdfStream)
        {
            try
            {
                // For now, return placeholder. You'll need to add a PDF library like iTextSharp
                return Task.FromResult("PDF text extraction requires additional library. Please install itext7 or similar.");
            }
            catch
            {
                return Task.FromResult("Error extracting PDF text");
            }
        }
    }

    // Request/Response models
    public class FeenChatRequest
    {
        public string Message { get; set; } = string.Empty;
        public string? Query { get; set; }
        public string? ModelProvider { get; set; } = "openai"; // "openai" or "deepseek"
        public List<QuantResearchAgent.Services.FeenRAGenticService.ConversationMessage>? ConversationHistory { get; set; }
    }

    public class FeenChatResponse
    {
        public required string Message { get; set; }
        public required List<QuantResearchAgent.Services.FeenRAGenticService.ToolUsage> ToolsUsed { get; set; }
        public required string ModelProvider { get; set; }
        public DateTime Timestamp { get; set; }
        public required List<QuantResearchAgent.Services.FeenRAGenticService.ConversationMessage> ConversationHistory { get; set; }
    }

    public class ResearchRequest
    {
        public string Query { get; set; } = string.Empty;
    }

    public class VideoAnalysisRequest
    {
        public string VideoUrl { get; set; } = string.Empty;
    }

    public class VideoSearchRequest
    {
        public string Query { get; set; } = string.Empty;
        public int MaxResults { get; set; } = 10;
    }

    public class PaperSearchRequest
    {
        public string Query { get; set; } = string.Empty;
        public int MaxResults { get; set; } = 20;
    }

    public class PaperAnalysisRequest
    {
        public string PaperUrl { get; set; } = string.Empty;
    }

    public class SynthesisRequest
    {
        public string Topic { get; set; } = string.Empty;
        public List<string> PaperUrls { get; set; } = new();
        public int MaxPapers { get; set; } = 10;
    }

    public class QuickInsightsRequest
    {
        public string Url { get; set; } = string.Empty;
        public string? Title { get; set; }
    }

    public class DeepAnalyzeRequest
    {
        public string Url { get; set; } = string.Empty;
        public string? Title { get; set; }
        public string? StrategyName { get; set; }
    }

    public class ReportRequest
    {
        public string Symbol { get; set; } = string.Empty;
        public string ReportType { get; set; } = "comprehensive";
    }

    public class LinkedInScrapeRequest
    {
        public string Url { get; set; } = string.Empty;
    }

    public class LoadPaperRequest
    {
        public string Url { get; set; } = string.Empty;
    }

    public class AskQuestionRequest
    {
        public string CollectionName { get; set; } = string.Empty;
        public string Question { get; set; } = string.Empty;
    }

    public class LoadVideoRequest
    {
        public string VideoUrl { get; set; } = string.Empty;
    }

    public class AnalyzeVideoContentRequest
    {
        public List<VideoInfo> Videos { get; set; } = new();
    }

    public class VideoInfo
    {
        public string VideoId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Transcript { get; set; } = string.Empty;
    }

    public class VideoChatRequest
    {
        public string Question { get; set; } = string.Empty;
        public List<VideoInfo> Videos { get; set; } = new();
        public List<string> ConversationHistory { get; set; } = new();
    }

    public class ResearchResponse
    {
        public string Result { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
        public string Type { get; set; } = string.Empty;
    }
}
