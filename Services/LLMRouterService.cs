using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services
{
    public class LLMRouterService : ILLMService
    {
        private readonly OpenAIService _openAIService;
        private readonly DeepSeekService _deepSeekService;
        private readonly ILogger<LLMRouterService> _logger;

        public LLMRouterService(OpenAIService openAIService, DeepSeekService deepSeekService, ILogger<LLMRouterService> logger)
        {
            _openAIService = openAIService;
            _deepSeekService = deepSeekService;
            _logger = logger;
        }

        // Default: try DeepSeek first, then fall back to OpenAI
        public async Task<string> GetChatCompletionAsync(string prompt)
        {
            try
            {
                return await _deepSeekService.GetChatCompletionAsync(prompt);
            }
            catch (Exception deepSeekEx)
            {
                _logger.LogWarning(deepSeekEx, "DeepSeek failed, falling back to OpenAI");
                try
                {
                    return await _openAIService.GetChatCompletionAsync(prompt);
                }
                catch (Exception openAiEx)
                {
                    _logger.LogError(openAiEx, "Both DeepSeek and OpenAI failed");
                    throw new Exception($"Both LLM providers failed. DeepSeek: {deepSeekEx.Message}, OpenAI: {openAiEx.Message}");
                }
            }
        }

        // Advanced: allow explicit provider selection
        public async Task<string> GetChatCompletionAsync(string prompt, string provider)
        {
            if (provider.ToLower() == "deepseek")
                return await _deepSeekService.GetChatCompletionAsync(prompt);
            
            // For openai, try it first, then fall back to deepseek
            if (provider.ToLower() == "openai")
            {
                try
                {
                    return await _openAIService.GetChatCompletionAsync(prompt);
                }
                catch (Exception openAiEx)
                {
                    _logger.LogWarning(openAiEx, "OpenAI failed, falling back to DeepSeek");
                    return await _deepSeekService.GetChatCompletionAsync(prompt);
                }
            }
            
            // Default: try deepseek first
            return await GetChatCompletionAsync(prompt);
        }
    }
}
