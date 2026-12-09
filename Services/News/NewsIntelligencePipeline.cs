#nullable enable

using System.Globalization;
using System.Text.RegularExpressions;

namespace QuantResearchAgent.Services.News;

public sealed record NewsArticleInput(
    string Id,
    string Title,
    string Source,
    string Category,
    DateTimeOffset PublishedUtc,
    string Summary);

public sealed record NewsStoryCluster(
    string ClusterId,
    string LeadTitle,
    string Category,
    List<string> ArticleIds,
    int SourceCount,
    int ArticleCount,
    string Velocity,
    bool IsBreaking,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LatestUtc);

public sealed record NewsCorrelationSignal(
    string SignalType,
    string Severity,
    string CategoryOrTopic,
    string Description,
    int Count,
    double? Ratio = null);

public sealed record NewsSentimentScore(
    string Label,
    double Score,
    double Confidence);

/// <summary>
/// In-process zero-LLM news intelligence pipeline modeled on Fincept's
/// NewsClusterService, NewsSignalDetector, and NewsNlpEngine (VADER/lexicon):
/// - Chronological inverted-index Jaccard story clustering (24h window, &gt;=0.25 or &gt;=0.20 same-category)
/// - True hour-over-hour velocity_spike, 3-source triangulation, hotspot_escalation, military_surge
/// - Finance-augmented VADER/lexicon sentiment with negation handling
/// </summary>
public sealed class NewsIntelligencePipeline
{
    private static readonly Regex TokenRegex = new(@"[a-z0-9]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "with", "from", "this", "have", "has", "had", "was", "were",
        "are", "but", "not", "you", "all", "can", "will", "its", "into", "over", "after", "says",
        "said", "amid", "as", "on", "in", "at", "to", "of", "by", "is", "it", "be", "or", "an",
        "new", "more", "than", "about", "what", "when", "why", "how", "who"
    };

    private static readonly string[] ConflictKeywords =
    [
        "war", "airstrike", "missile", "bombing", "shelling", "ceasefire", "invasion",
        "escalation", "casualties", "attack", "clash", "offensive", "artillery", "strike", "hostilities"
    ];

    private static readonly string[] MilitaryKeywords =
    [
        "troops", "deployment", "carrier", "naval", "destroyer", "fighter", "jets", "drone",
        "mobilization", "nato", "pentagon", "brigade", "submarine", "blockade", "defense"
    ];

    private static readonly HashSet<string> NegationWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "not", "no", "never", "neither", "nor", "without", "fails", "failed", "fail", "unable", "unlikely", "lack", "lacks"
    };

    private static readonly Dictionary<string, double> FinanceLexicon = new(StringComparer.OrdinalIgnoreCase)
    {
        ["surge"] = 0.75, ["surges"] = 0.75, ["surged"] = 0.75,
        ["rally"] = 0.70, ["rallies"] = 0.70, ["rallied"] = 0.70,
        ["beat"] = 0.65, ["beats"] = 0.65, ["beating"] = 0.65,
        ["upgrade"] = 0.65, ["upgraded"] = 0.65, ["outperform"] = 0.60,
        ["boom"] = 0.70, ["record"] = 0.45, ["growth"] = 0.50,
        ["bullish"] = 0.80, ["gain"] = 0.50, ["gains"] = 0.50,
        ["profit"] = 0.45, ["profits"] = 0.45, ["strong"] = 0.45,
        ["soar"] = 0.75, ["soars"] = 0.75, ["breakout"] = 0.55,
        ["approval"] = 0.50, ["approved"] = 0.50, ["expand"] = 0.45, ["expansion"] = 0.45,

        ["plunge"] = -0.80, ["plunges"] = -0.80, ["plunged"] = -0.80,
        ["crash"] = -0.85, ["crashes"] = -0.85, ["crashed"] = -0.85,
        ["miss"] = -0.60, ["misses"] = -0.60, ["missed"] = -0.60,
        ["downgrade"] = -0.65, ["downgraded"] = -0.65, ["underperform"] = -0.60,
        ["bearish"] = -0.80, ["loss"] = -0.55, ["losses"] = -0.55,
        ["slump"] = -0.65, ["slumps"] = -0.65, ["drop"] = -0.45, ["drops"] = -0.45,
        ["default"] = -0.85, ["bankruptcy"] = -0.90, ["bankrupt"] = -0.90,
        ["sanctions"] = -0.60, ["tariff"] = -0.40, ["tariffs"] = -0.40,
        ["recession"] = -0.75, ["layoffs"] = -0.60, ["fraud"] = -0.85,
        ["warning"] = -0.50, ["warn"] = -0.45, ["warns"] = -0.45, ["weak"] = -0.50,
        ["investigation"] = -0.50, ["probe"] = -0.40, ["halt"] = -0.50,
    };

    private sealed class MutableCluster
    {
        public string ClusterId { get; init; } = string.Empty;
        public string LeadTitle { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public List<string> ArticleIds { get; } = new();
        public HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<HashSet<string>> RecentTokenSets { get; } = new(); // seed + up to 3 most recent
        public HashSet<string> SeedTokens { get; init; } = new();
        public DateTimeOffset FirstSeenUtc { get; set; }
        public DateTimeOffset LatestUtc { get; set; }
        public List<DateTimeOffset> Timestamps { get; } = new();
    }

    public List<NewsStoryCluster> ClusterArticles(IReadOnlyList<NewsArticleInput> articles, DateTimeOffset? referenceNow = null)
    {
        if (articles.Count == 0) return new();

        var now = referenceNow ?? articles.Max(a => a.PublishedUtc);
        // Chronological order guarantees deterministic cluster IDs across refreshes
        var ordered = articles
            .OrderBy(a => a.PublishedUtc)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToList();

        var clusters = new List<MutableCluster>();
        var invertedIndex = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        foreach (var art in ordered)
        {
            var tokens = ExtractTokens(art.Title);
            if (tokens.Count == 0) continue;

            // Candidate clusters via inverted index
            var candidateIndices = new HashSet<int>();
            foreach (var tok in tokens)
            {
                if (invertedIndex.TryGetValue(tok, out var list))
                {
                    foreach (int idx in list) candidateIndices.Add(idx);
                }
            }

            int bestClusterIdx = -1;
            double bestSim = 0;

            foreach (int idx in candidateIndices)
            {
                var cl = clusters[idx];
                if ((art.PublishedUtc - cl.FirstSeenUtc).TotalHours > 24.0) continue;

                double threshold = string.Equals(cl.Category, art.Category, StringComparison.OrdinalIgnoreCase)
                    ? 0.20
                    : 0.25;

                // Compare against seed + up to 3 most recent members
                double sim = Jaccard(tokens, cl.SeedTokens);
                foreach (var memberTokens in cl.RecentTokenSets)
                {
                    sim = Math.Max(sim, Jaccard(tokens, memberTokens));
                }

                if (sim >= threshold && sim > bestSim)
                {
                    bestSim = sim;
                    bestClusterIdx = idx;
                }
            }

            if (bestClusterIdx >= 0)
            {
                var target = clusters[bestClusterIdx];
                target.ArticleIds.Add(art.Id);
                target.Sources.Add(art.Source);
                target.Timestamps.Add(art.PublishedUtc);
                if (art.PublishedUtc > target.LatestUtc) target.LatestUtc = art.PublishedUtc;

                target.RecentTokenSets.Add(tokens);
                if (target.RecentTokenSets.Count > 3)
                {
                    target.RecentTokenSets.RemoveAt(0);
                }

                foreach (var tok in tokens)
                {
                    if (!invertedIndex.TryGetValue(tok, out var list))
                    {
                        list = new List<int>();
                        invertedIndex[tok] = list;
                    }
                    if (!list.Contains(bestClusterIdx)) list.Add(bestClusterIdx);
                }
            }
            else
            {
                int newIdx = clusters.Count;
                var cl = new MutableCluster
                {
                    ClusterId = $"cl_{art.Id}",
                    LeadTitle = art.Title,
                    Category = art.Category,
                    SeedTokens = tokens,
                    FirstSeenUtc = art.PublishedUtc,
                    LatestUtc = art.PublishedUtc,
                };
                cl.ArticleIds.Add(art.Id);
                cl.Sources.Add(art.Source);
                cl.Timestamps.Add(art.PublishedUtc);
                clusters.Add(cl);

                foreach (var tok in tokens)
                {
                    if (!invertedIndex.TryGetValue(tok, out var list))
                    {
                        list = new List<int>();
                        invertedIndex[tok] = list;
                    }
                    list.Add(newIdx);
                }
            }
        }

        return clusters
            .Select(c =>
            {
                int recent1h = c.Timestamps.Count(t => (now - t).TotalHours <= 1.0 && t <= now);
                int prev1h = c.Timestamps.Count(t => (now - t).TotalHours is > 1.0 and <= 2.0);
                string velocity = recent1h >= 2 && recent1h > prev1h ? "rising"
                    : (recent1h < prev1h ? "falling" : "stable");
                bool isBreaking = c.Sources.Count >= 3 && (now - c.LatestUtc).TotalHours <= 2.0;

                return new NewsStoryCluster(
                    c.ClusterId,
                    c.LeadTitle,
                    c.Category,
                    c.ArticleIds,
                    c.Sources.Count,
                    c.ArticleIds.Count,
                    velocity,
                    isBreaking,
                    c.FirstSeenUtc,
                    c.LatestUtc);
            })
            .OrderByDescending(c => c.SourceCount)
            .ThenByDescending(c => c.ArticleCount)
            .ThenByDescending(c => c.LatestUtc)
            .ToList();
    }

    public List<NewsCorrelationSignal> DetectSignals(IReadOnlyList<NewsArticleInput> articles, DateTimeOffset? referenceNow = null)
    {
        var signals = new List<NewsCorrelationSignal>();
        if (articles.Count == 0) return signals;

        var now = referenceNow ?? articles.Max(a => a.PublishedUtc);
        var h1Start = now.AddHours(-1);
        var h2Start = now.AddHours(-2);

        // 1. True hour-over-hour velocity_spike per category
        foreach (var grp in articles.GroupBy(a => a.Category, StringComparer.OrdinalIgnoreCase))
        {
            int cur1h = grp.Count(a => a.PublishedUtc >= h1Start && a.PublishedUtc <= now);
            int prev1h = grp.Count(a => a.PublishedUtc >= h2Start && a.PublishedUtc < h1Start);

            if (cur1h >= 5 && (prev1h == 0 ? cur1h >= 5 : cur1h >= 3.0 * prev1h))
            {
                double ratio = prev1h > 0 ? (double)cur1h / prev1h : cur1h;
                string sev = ratio >= 5.0 ? "HIGH" : "MEDIUM";
                signals.Add(new NewsCorrelationSignal(
                    "velocity_spike",
                    sev,
                    grp.Key,
                    $"{grp.Key}: {cur1h} articles in last 1h vs {prev1h} in prior 1h ({ratio:F1}x)",
                    cur1h,
                    Math.Round(ratio, 2)));
            }
        }

        // 2. Triangulation: normalized 50-char headline prefix corroborated by >= 3 distinct sources
        var triGroups = articles
            .Select(a => (Article: a, Prefix: NormalizePrefix(a.Title, 50)))
            .Where(x => x.Prefix.Length >= 12)
            .GroupBy(x => x.Prefix, StringComparer.Ordinal);

        foreach (var grp in triGroups)
        {
            var distinctSources = grp.Select(x => x.Article.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctSources.Count >= 3)
            {
                var sample = grp.First().Article;
                signals.Add(new NewsCorrelationSignal(
                    "triangulation",
                    "HIGH",
                    sample.Category,
                    $"Corroborated by {distinctSources.Count} independent sources: {sample.Title}",
                    distinctSources.Count));
            }
        }

        // 3. Hotspot escalation & Military surge (recent 6h window)
        var recent6h = articles.Where(a => (now - a.PublishedUtc).TotalHours <= 6.0).ToList();
        int conflictHits = 0;
        int militaryHits = 0;
        foreach (var art in recent6h)
        {
            var text = $"{art.Title} {art.Summary}";
            if (ConflictKeywords.Any(kw => ContainsWord(text, kw))) conflictHits++;
            if (MilitaryKeywords.Any(kw => ContainsWord(text, kw))) militaryHits++;
        }

        if (conflictHits >= 10)
        {
            signals.Add(new NewsCorrelationSignal(
                "hotspot_escalation",
                conflictHits >= 20 ? "CRITICAL" : "HIGH",
                "Geopolitics",
                $"Elevated conflict terminology across {conflictHits} articles in last 6h",
                conflictHits));
        }

        if (militaryHits >= 8)
        {
            signals.Add(new NewsCorrelationSignal(
                "military_surge",
                militaryHits >= 15 ? "CRITICAL" : "HIGH",
                "Defense",
                $"Elevated military movement terminology across {militaryHits} articles in last 6h",
                militaryHits));
        }

        return signals;
    }

    public NewsSentimentScore AnalyzeSentiment(string? title, string? summary = null)
    {
        var text = $"{title} {summary}".Trim();
        if (string.IsNullOrEmpty(text))
            return new NewsSentimentScore("NEUTRAL", 0.0, 0.0);

        var matches = TokenRegex.Matches(text);
        if (matches.Count == 0)
            return new NewsSentimentScore("NEUTRAL", 0.0, 0.0);

        double sum = 0;
        int hits = 0;

        for (int i = 0; i < matches.Count; i++)
        {
            var word = matches[i].Value;
            if (!FinanceLexicon.TryGetValue(word, out double valence)) continue;

            // Check preceding up to 3 tokens for negation ("fails to beat", "not surge")
            bool negated = false;
            for (int j = Math.Max(0, i - 3); j < i; j++)
            {
                if (NegationWords.Contains(matches[j].Value))
                {
                    negated = true;
                    break;
                }
            }

            if (negated) valence = -0.8 * valence;
            sum += valence;
            hits++;
        }

        if (hits == 0)
            return new NewsSentimentScore("NEUTRAL", 0.0, 0.0);

        // VADER-style saturation normalization
        double normalized = sum / Math.Sqrt((sum * sum) + 2.5);
        double confidence = Math.Min(1.0, Math.Abs(normalized) * (0.5 + Math.Min(0.5, hits * 0.12)));

        string label = normalized >= 0.15 ? "BULLISH"
            : (normalized <= -0.15 ? "BEARISH" : "NEUTRAL");

        return new NewsSentimentScore(label, Math.Round(normalized, 3), Math.Round(confidence, 3));
    }

    private static HashSet<string> ExtractTokens(string title)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TokenRegex.Matches(title))
        {
            var tok = m.Value.ToLowerInvariant();
            if (!StopWords.Contains(tok)) set.Add(tok);
        }
        return set;
    }

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        int intersection = 0;
        foreach (var item in a)
        {
            if (b.Contains(item)) intersection++;
        }
        int union = a.Count + b.Count - intersection;
        return union > 0 ? (double)intersection / union : 0;
    }

    private static string NormalizePrefix(string title, int maxLen)
    {
        var clean = WhitespaceRegex.Replace(
            Regex.Replace(title.ToLowerInvariant(), @"[^a-z0-9\s]", " "),
            " ").Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen];
    }

    private static bool ContainsWord(string text, string keyword) =>
        text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}
