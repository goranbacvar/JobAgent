using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Hermes.Infrastructure.Services;

/// <summary>
/// Calls the Tavily Search API (https://tavily.com) to find job listings
/// based on user preferences. Results are returned as structured JSON
/// that can be parsed into Job entities for the Kanban board.
/// </summary>
public class TavilySearchService : ITavilySearchService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<TavilySearchService> _logger;

    private const string TavilyApiUrl = "https://api.tavily.com/search";

    public TavilySearchService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<TavilySearchService> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TavilyResponse> SearchJobsAsync(
        string preferredJobTitle,
        string countries,
        string workspaceType,
        string jobTypes,
        string searchMethods,
        CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("Tavily API key is not configured. Set Tavily:ApiKey in appsettings.json.");
            return new TavilyResponse();
        }

        // Detect the primary country code to use locale-specific settings
        var countryCodes = (countries ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.Trim().ToUpperInvariant())
            .Where(c => c.Length == 2)
            .ToList();

        var primaryCountry = countryCodes.FirstOrDefault();

        // Load search profiles from configuration (LinkedIn, Indeed, etc.)
        var profiles = LoadSearchProfiles(primaryCountry);
        var enabledProfiles = profiles.Where(p => p.Enabled).OrderBy(p => p.Priority).ToList();

        // Build a base query from user preferences
        var baseQuery = BuildLocalizedJobQuery(preferredJobTitle, countryCodes, workspaceType, jobTypes, searchMethods, null);

        // Run one search per profile — each targets a specific job board
        var allResults = new List<TavilyResultItem>();
        var profileQueries = new List<string>();

        foreach (var profile in enabledProfiles)
        {
            var profileQuery = $"{baseQuery} {profile.QuerySuffix}";
            profileQueries.Add(profile.QuerySuffix);

            _logger.LogInformation("Searching Tavily via profile '{Profile}'. Query: {Query} (countries: {Countries})",
                profile.Name, profileQuery, string.Join(",", countryCodes));

            try
            {
                var requestBody = new Dictionary<string, object?>
                {
                    ["api_key"] = apiKey,
                    ["query"] = profileQuery,
                    ["search_depth"] = "advanced",
                    ["include_answer"] = false,
                    ["include_images"] = false,
                    ["include_raw_content"] = false,
                    ["max_results"] = profile.MaxResults
                };

                // Only restrict domains if the profile specifies them
                if (profile.Domains.Count > 0)
                    requestBody["include_domains"] = profile.Domains;

                var response = await _httpClient.PostAsJsonAsync(TavilyApiUrl, requestBody, ct);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(ct);
                    _logger.LogWarning("Tavily profile '{Profile}' returned {StatusCode}: {Error}",
                        profile.Name, response.StatusCode, errorBody);
                    continue;
                }

                var rawJson = await response.Content.ReadAsStringAsync(ct);
                var result = JsonSerializer.Deserialize<TavilyApiResponse>(rawJson, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (result?.Results is null || result.Results.Count == 0)
                {
                    _logger.LogInformation("Profile '{Profile}' returned no results", profile.Name);
                    continue;
                }

                var profileResults = result.Results
                    .Where(r => !string.IsNullOrWhiteSpace(r.Title))
                    .Select(r => new TavilyResultItem
                    {
                        Title = r.Title,
                        Url = r.Url,
                        Content = r.Content,
                        Score = r.Score
                    })
                    .ToList();

                allResults.AddRange(profileResults);
                _logger.LogInformation("Profile '{Profile}' returned {Count} results", profile.Name, profileResults.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Tavily search failed for profile '{Profile}'", profile.Name);
            }
        }

        // Fallback: if no profiles or all profiles failed, do a general search
        if (allResults.Count == 0)
        {
            var fallbackQuery = baseQuery;
            _logger.LogInformation("No profile results, running fallback search. Query: {Query}", fallbackQuery);

            try
            {
                var requestBody = new
                {
                    api_key = apiKey,
                    query = fallbackQuery,
                    search_depth = "advanced",
                    include_answer = true,
                    include_images = false,
                    include_raw_content = false,
                    max_results = 10
                };

                var response = await _httpClient.PostAsJsonAsync(TavilyApiUrl, requestBody, ct);

                if (response.IsSuccessStatusCode)
                {
                    var rawJson = await response.Content.ReadAsStringAsync(ct);
                    var result = JsonSerializer.Deserialize<TavilyApiResponse>(rawJson, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

                    if (result?.Results is not null)
                    {
                        allResults = result.Results
                            .Where(r => !string.IsNullOrWhiteSpace(r.Title))
                            .Select(r => new TavilyResultItem
                            {
                                Title = r.Title,
                                Url = r.Url,
                                Content = r.Content,
                                Score = r.Score
                            })
                            .ToList();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fallback Tavily search failed");
            }
        }

        // Deduplicate by URL
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueResults = new List<TavilyResultItem>();
        foreach (var r in allResults)
        {
            if (!string.IsNullOrWhiteSpace(r.Url) && seenUrls.Add(r.Url))
                uniqueResults.Add(r);
            else if (string.IsNullOrWhiteSpace(r.Url))
                uniqueResults.Add(r);
        }

        var combinedQuery = string.Join(" | ", enabledProfiles.Select(p => p.Name));
        _logger.LogInformation("Tavily returned {Count} total unique results from profiles: {Profiles}",
            uniqueResults.Count, combinedQuery);

        return new TavilyResponse
        {
            Answer = null,
            Query = combinedQuery,
            ResponseTime = 0,
            Results = uniqueResults
        };
    }

    private string ResolveApiKey()
    {
        // 1. Environment variable
        var envKey = Environment.GetEnvironmentVariable("TAVILY_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
            return envKey.Trim();

        // 2. appsettings.json
        var configKey = _configuration["Tavily:ApiKey"];
        if (!string.IsNullOrWhiteSpace(configKey))
            return configKey.Trim();

        return string.Empty;
    }

    /// <summary>
    /// Builds a plain-English job search query without country-specific translations.
    /// Country codes are resolved to English names only for improved search relevance.
    /// </summary>
    /// <summary>
    /// Builds a focused job search query using the job title and preferences.
    /// </summary>
    private static string BuildLocalizedJobQuery(
        string jobTitle,
        List<string> countryCodes,
        string workspaceType,
        string jobTypes,
        string searchMethods,
        CountrySearchInfo? _ = null)
    {
        var title = string.IsNullOrWhiteSpace(jobTitle) ? "software engineer" : jobTitle.Trim();

        var parts = new List<string>();

        // 1. Exact job title (quoted)
        parts.Add($"\"{title}\"");

        // 2. Add C# when .NET is in the title
        var titleLower = title.ToLowerInvariant();
        if (titleLower.Contains(".net") || titleLower.Contains("net"))
        {
            parts.Add("c#");
        }

        // 3. Location
        if (countryCodes.Count > 0)
        {
            var locationParts = new List<string>();
            foreach (var code in countryCodes)
            {
                var name = CountryCodeToName(code) ?? code;
                if (name is not null)
                    locationParts.Add(name);
            }
            if (locationParts.Count > 0)
                parts.Add($"({string.Join(" OR ", locationParts)})");
        }

        // 4. Workspace type
        if (!string.IsNullOrWhiteSpace(workspaceType))
        {
            var wsTypes = workspaceType.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var wsLabels = new List<string>();
            foreach (var ws in wsTypes)
            {
                wsLabels.Add(ws.ToLowerInvariant() switch
                {
                    "remote" => "remote",
                    "onsite" => "onsite",
                    "hybrid" => "hybrid",
                    _ => ws
                });
            }
            if (wsLabels.Count > 0)
                parts.Add(string.Join(" or ", wsLabels));
        }

        // 5. Job type
        if (!string.IsNullOrWhiteSpace(jobTypes))
        {
            var jobTypeLabels = new List<string>();
            foreach (var jt in jobTypes.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = jt.Trim().ToLowerInvariant();
                jobTypeLabels.Add(trimmed switch
                {
                    "full_time" => "full-time",
                    "part_time" => "part-time",
                    "contractor" => "contract",
                    "internship" => "internship",
                    _ => trimmed
                });
            }
            if (jobTypeLabels.Count > 0)
                parts.Add(string.Join(" ", jobTypeLabels));
        }

        // 6. Search method
        if (!string.IsNullOrWhiteSpace(searchMethods) && searchMethods.Contains("keywords", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("hiring");
        }

        return string.Join(" ", parts);
    }

    /// <summary>
    /// Locale-specific search information for a country.
    /// </summary>
    private sealed record CountrySearchInfo(
        string Language,
        string CountryName,
        string JobWord,
        string HiringWord,
        Dictionary<string, string>? WorkspaceTypeTranslations,
        Dictionary<string, string>? JobTypeTranslations,
        Dictionary<string, string>? CommonTitleTranslations,
        List<string> LocalDomains)
    {
        public string TranslateJobTitle(string title)
        {
            if (CommonTitleTranslations is null) return title;
            var lower = title.ToLowerInvariant();
            foreach (var (en, localized) in CommonTitleTranslations)
            {
                if (lower.Contains(en))
                    return title.Replace(en, localized, StringComparison.OrdinalIgnoreCase);
            }
            return title;
        }

        public string TranslateWorkspaceType(string type) =>
            WorkspaceTypeTranslations?.GetValueOrDefault(type) ?? type;

        public string TranslateJobType(string type) =>
            JobTypeTranslations?.GetValueOrDefault(type) ?? type;
    }

    /// <summary>
    /// Returns locale-specific search info for a country code, or null for unknown codes.
    /// </summary>
    private static CountrySearchInfo? GetCountrySearchInfo(string code)
    {
        return code.ToUpperInvariant() switch
        {
            // German-speaking
            "DE" => new("de", "Deutschland", "Stelle", "Einstellung",
                new() { { "remote", "Remote" }, { "onsite", "vor Ort" }, { "hybrid", "Hybrid" } },
                new() { { "full_time", "Vollzeit" }, { "part_time", "Teilzeit" }, { "contractor", "Befristet" }, { "internship", "Praktikum" } },
                new() { { "software engineer", "Softwareentwickler" }, { "developer", "Entwickler" }, { "engineer", "Ingenieur" } },
                new() { "stepstone.de", "monster.de", "indeed.de", "xing.com", "jobvector.de", "stellenanzeigen.de", "karriere.at" }),

            "AT" => new("de", "Österreich", "Stelle", "Einstellung",
                new() { { "remote", "Remote" }, { "onsite", "vor Ort" }, { "hybrid", "Hybrid" } },
                new() { { "full_time", "Vollzeit" }, { "part_time", "Teilzeit" }, { "contractor", "Befristet" }, { "internship", "Praktikum" } },
                new() { { "software engineer", "Softwareentwickler" }, { "developer", "Entwickler" }, { "engineer", "Ingenieur" } },
                new() { "karriere.at", "stepstone.at", "monster.at", "jobs.at" }),

            "CH" => new("de", "Schweiz", "Stelle", "Einstellung",
                new() { { "remote", "Remote" }, { "onsite", "vor Ort" }, { "hybrid", "Hybrid" } },
                new() { { "full_time", "Vollzeit" }, { "part_time", "Teilzeit" }, { "contractor", "Befristet" }, { "internship", "Praktikum" } },
                new() { { "software engineer", "Softwareentwickler" }, { "developer", "Entwickler" }, { "engineer", "Ingenieur" } },
                new() { "jobs.ch", "jobscout24.ch", "jobup.ch", "indeed.ch" }),

            // Luxembourg
            "LU" => new("fr", "Luxembourg", "emploi", "recrutement",
                new() { { "remote", "distanciel" }, { "onsite", "sur place" }, { "hybrid", "hybride" } },
                new() { { "full_time", "temps plein" }, { "part_time", "temps partiel" }, { "contractor", "CDD" }, { "internship", "stage" } },
                new() { { "software engineer", "ingénieur logiciel" }, { "developer", "développeur" }, { "engineer", "ingénieur" } },
                new() { "moovijob.com", "jobs.lu", "indeed.lu", "monster.lu", "adzuna.lu", "linkedin.com", "eures.europa.eu" }),

            // French-speaking
            "FR" => new("fr", "France", "emploi", "recrutement",
                new() { { "remote", "distanciel" }, { "onsite", "sur site" }, { "hybrid", "hybride" } },
                new() { { "full_time", "temps plein" }, { "part_time", "temps partiel" }, { "contractor", "CDD" }, { "internship", "stage" } },
                new() { { "software engineer", "ingénieur logiciel" }, { "developer", "développeur" }, { "engineer", "ingénieur" } },
                new() { "france-emploi.fr", "indeed.fr", "monster.fr", "leboncoin.fr", "apec.fr", "lesjeudis.com", "regionsjob.com" }),

            "BE" => new("fr", "Belgique", "emploi", "recrutement",
                new() { { "remote", "distanciel" }, { "onsite", "sur site" }, { "hybrid", "hybride" } },
                new() { { "full_time", "temps plein" }, { "part_time", "temps partiel" }, { "contractor", "CDD" }, { "internship", "stage" } },
                new() { { "software engineer", "ingénieur logiciel" }, { "developer", "développeur" } },
                new() { "indeed.be", "jobat.be", "stepstone.be", "actiris.be", "vdab.be" }),

            // Spanish-speaking
            "ES" => new("es", "España", "trabajo", "contratación",
                new() { { "remote", "remoto" }, { "onsite", "presencial" }, { "hybrid", "híbrido" } },
                new() { { "full_time", "jornada completa" }, { "part_time", "media jornada" }, { "contractor", "contrato" }, { "internship", "prácticas" } },
                new() { { "software engineer", "ingeniero de software" }, { "developer", "desarrollador" }, { "engineer", "ingeniero" } },
                new() { "infojobs.net", "indeed.es", "monster.es", "infoempleo.com", "trabajar.es", "tecnoc empleo" }),

            // Italian
            "IT" => new("it", "Italia", "lavoro", "assunzione",
                new() { { "remote", "remoto" }, { "onsite", "in sede" }, { "hybrid", "ibrido" } },
                new() { { "full_time", "tempo pieno" }, { "part_time", "part-time" }, { "contractor", "contratto" }, { "internship", "stage" } },
                new() { { "software engineer", "ingegnere software" }, { "developer", "sviluppatore" }, { "engineer", "ingegnere" } },
                new() { "indeed.it", "monster.it", "infojobs.it", "subito.it", "lavoro.org" }),

            // Dutch
            "NL" => new("nl", "Nederland", "baan", "aannemen",
                new() { { "remote", "remote" }, { "onsite", "op locatie" }, { "hybrid", "hybride" } },
                new() { { "full_time", "fulltime" }, { "part_time", "parttime" }, { "contractor", "contract" }, { "internship", "stage" } },
                new() { { "software engineer", "software ingenieur" }, { "developer", "ontwikkelaar" } },
                new() { "indeed.nl", "monsterboard.nl", "nationalevacaturebank.nl", "jobbird.com", "linkedin.com" }),

            // Swedish
            "SE" => new("sv", "Sverige", "jobb", "anställning",
                new() { { "remote", "distans" }, { "onsite", "på plats" }, { "hybrid", "hybrid" } },
                new() { { "full_time", "heltid" }, { "part_time", "deltid" }, { "contractor", "kontrakt" }, { "internship", "praktik" } },
                new() { { "software engineer", "programvaruingenjör" }, { "developer", "utvecklare" } },
                new() { "arbetsformedlingen.se", "indeed.se", "monster.se", "linkedin.com" }),

            // Norwegian
            "NO" => new("no", "Norge", "jobb", "ansette",
                new() { { "remote", "remote" }, { "onsite", "på stedet" }, { "hybrid", "hybrid" } },
                new() { { "full_time", "heltid" }, { "part_time", "deltid" }, { "contractor", "kontrakt" }, { "internship", "praksis" } },
                new() { { "developer", "utvikler" } },
                new() { "finn.no", "indeed.no", "monster.no", "nav.no" }),

            // Danish
            "DK" => new("da", "Danmark", "job", "ansættelse",
                new() { { "remote", "remote" }, { "onsite", "på stedet" }, { "hybrid", "hybrid" } },
                new() { { "full_time", "fuldtid" }, { "part_time", "deltid" }, { "contractor", "kontrakt" }, { "internship", "praktik" } },
                new() { { "developer", "udvikler" } },
                new() { "jobindex.dk", "indeed.dk", "monster.dk", "ofir.dk" }),

            // Portuguese
            "PT" => new("pt", "Portugal", "emprego", "contratação",
                new() { { "remote", "remoto" }, { "onsite", "presencial" }, { "hybrid", "híbrido" } },
                new() { { "full_time", "tempo integral" }, { "part_time", "meio período" }, { "contractor", "contrato" }, { "internship", "estágio" } },
                new() { { "software engineer", "engenheiro de software" }, { "developer", "desenvolvedor" } },
                new() { "indeed.pt", "monster.pt", "net-empregos.pt", "expressoemprego.pt", "linkedin.com" }),

            "BR" => new("pt", "Brasil", "emprego", "contratação",
                new() { { "remote", "remoto" }, { "onsite", "presencial" }, { "hybrid", "híbrido" } },
                new() { { "full_time", "tempo integral" }, { "part_time", "meio período" }, { "contractor", "PJ" }, { "internship", "estágio" } },
                new() { { "software engineer", "engenheiro de software" }, { "developer", "desenvolvedor" } },
                new() { "catho.com.br", "indeed.com.br", "infojobs.com.br", "gupy.io", "vagas.com.br", "linkedin.com" }),

            // Polish
            "PL" => new("pl", "Polska", "praca", "zatrudnienie",
                new() { { "remote", "zdalna" }, { "onsite", "stacjonarna" }, { "hybrid", "hybrydowa" } },
                new() { { "full_time", "pełny etat" }, { "part_time", "pół etatu" }, { "contractor", "kontrakt" }, { "internship", "staż" } },
                new() { { "software engineer", "inżynier oprogramowania" }, { "developer", "programista" } },
                new() { "pracuj.pl", "indeed.pl", "gazetapraca.pl", "infopraca.pl", "linkedin.com" }),

            // Czech
            "CZ" => new("cs", "Česká republika", "práce", "nábor",
                new() { { "remote", "remote" }, { "onsite", "na místě" }, { "hybrid", "hybridní" } },
                new() { { "full_time", "plný úvazek" }, { "part_time", "částečný úvazek" }, { "contractor", "smlouva" }, { "internship", "stáž" } },
                new() { { "developer", "vývojář" } },
                new() { "jobs.cz", "prace.cz", "indeed.cz", "profesia.cz", "linkedin.com" }),

            // Croatian
            "HR" => new("hr", "Hrvatska", "posao", "zapošljavanje",
                new() { { "remote", "remote" }, { "onsite", "na licu mjesta" }, { "hybrid", "hibridno" } },
                new() { { "full_time", "puno radno vrijeme" }, { "part_time", "skraćeno radno vrijeme" }, { "contractor", "ugovor" }, { "internship", "pripravništvo" } },
                new() { { "software engineer", "inženjer software" }, { "developer", "programer" }, { "engineer", "inženjer" } },
                new() { "moj-posao.net", "posao.hr", "infogroup.hr", "indeed.hr", "jooble.org" }),

            // Japanese
            "JP" => new("ja", "日本", "求人", "採用",
                new() { { "remote", "リモート" }, { "onsite", "出社" }, { "hybrid", "ハイブリッド" } },
                new() { { "full_time", "正社員" }, { "part_time", "アルバイト" }, { "contractor", "契約社員" }, { "internship", "インターン" } },
                new() { { "software engineer", "ソフトウェアエンジニア" }, { "developer", "開発者" } },
                new() { "en-japan.com", "mynavi.jp", "indeed.jp", "doda.jp", "type.jp", "linkedin.com" }),

            // Chinese
            "CN" => new("zh", "中国", "招聘", "招聘",
                new() { { "remote", "远程" }, { "onsite", "现场" }, { "hybrid", "混合" } },
                new() { { "full_time", "全职" }, { "part_time", "兼职" }, { "contractor", "合同" }, { "internship", "实习" } },
                new() { { "software engineer", "软件工程师" }, { "developer", "开发人员" } },
                new() { "51job.com", "zhaopin.com", "liepin.com", "bosszhipin.com", "indeed.cn", "linkedin.com" }),

            // Russian
            "RU" => new("ru", "Россия", "вакансия", "найм",
                new() { { "remote", "удаленно" }, { "onsite", "в офисе" }, { "hybrid", "гибрид" } },
                new() { { "full_time", "полный день" }, { "part_time", "неполный день" }, { "contractor", "контракт" }, { "internship", "стажировка" } },
                new() { { "software engineer", "инженер-программист" }, { "developer", "разработчик" } },
                new() { "hh.ru", "superjob.ru", "indeed.ru", "rabota.ru", "linkedin.com" }),

            // Turkish
            "TR" => new("tr", "Türkiye", "iş", "işe alım",
                new() { { "remote", "uzaktan" }, { "onsite", "yerinde" }, { "hybrid", "hibrit" } },
                new() { { "full_time", "tam zamanlı" }, { "part_time", "yarı zamanlı" }, { "contractor", "sözleşmeli" }, { "internship", "staj" } },
                new() { { "software engineer", "yazılım mühendisi" }, { "developer", "geliştirici" } },
                new() { "kariyer.net", "indeed.com.tr", "yenibiris.com", "isbul.net", "linkedin.com" }),

            // Arabic-speaking
            "AE" => new("ar", "الإمارات العربية المتحدة", "وظيفة", "توظيف",
                new() { { "remote", "عن بعد" }, { "onsite", "في الموقع" }, { "hybrid", "هجين" } },
                new() { { "full_time", "دوام كامل" }, { "part_time", "دوام جزئي" }, { "contractor", "مقاول" }, { "internship", "تدريب" } },
                new() { { "software engineer", "مهندس برمجيات" }, { "developer", "مطور" } },
                new() { "bayt.com", "naukrigulf.com", "gulftalent.com", "indeed.ae", "linkedin.com" }),

            "SA" => new("ar", "المملكة العربية السعودية", "وظيفة", "توظيف",
                new() { { "remote", "عن بعد" }, { "onsite", "في الموقع" }, { "hybrid", "هجين" } },
                new() { { "full_time", "دوام كامل" }, { "part_time", "دوام جزئي" }, { "contractor", "مقاول" }, { "internship", "تدريب" } },
                new() { { "software engineer", "مهندس برمجيات" }, { "developer", "مطور" } },
                new() { "bayt.com", "naukrigulf.com", "gulftalent.com", "linkedin.com" }),

            // Nordic
            "FI" => new("fi", "Suomi", "työpaikka", "palkkaus",
                new() { { "remote", "etätyö" }, { "onsite", "paikan päällä" }, { "hybrid", "hybridi" } },
                new() { { "full_time", "kokoaikainen" }, { "part_time", "osa-aikainen" }, { "contractor", "sopimus" }, { "internship", "harjoittelu" } },
                new() { { "developer", "kehittäjä" } },
                new() { "mol.fi", "duunitori.fi", "indeed.fi", "monster.fi", "linkedin.com" }),

            // Baltic
            "EE" => new("et", "Eesti", "töökoht", "palkamine",
                null, null, null,
                new() { "cv.ee", "indeed.ee", "linkedin.com", "eures.europa.eu" }),

            "LV" => new("lv", "Latvija", "darbs", "pieņemšana darbā",
                null, null, null,
                new() { "cv.lv", "indeed.lv", "linkedin.com", "eures.europa.eu" }),

            "LT" => new("lt", "Lietuva", "darbas", "įdarbinimas",
                null, null, null,
                new() { "cv.lt", "indeed.lt", "linkedin.com", "eures.europa.eu" }),

            // Southeast Asia
            "SG" => new("en", "Singapore", "job", "hiring",
                null, null, null,
                new() { "jobstreet.com.sg", "indeed.com.sg", "mycareersfuture.gov.sg", "linkedin.com" }),

            "MY" => new("ms", "Malaysia", "pekerjaan", "pengambilan",
                null, null, null,
                new() { "jobstreet.com.my", "indeed.com.my", "hiredly.com", "linkedin.com" }),

            "PH" => new("fil", "Philippines", "trabaho", "pag-hire",
                null, null, null,
                new() { "jobstreet.com.ph", "indeed.com.ph", "jobs8.ph", "linkedin.com" }),

            // India
            "IN" => new("en", "India", "job", "hiring",
                null, null, null,
                new() { "naukri.com", "indeed.co.in", "monsterindia.com", "timesjobs.com", "linkedin.com" }),

            // Australia / NZ
            "AU" => new("en", "Australia", "job", "hiring",
                null, null, null,
                new() { "seek.com.au", "indeed.com.au", "au.jora.com", "careerone.com.au", "linkedin.com" }),

            "NZ" => new("en", "New Zealand", "job", "hiring",
                null, null, null,
                new() { "seek.co.nz", "indeed.co.nz", "tradejobs.co.nz", "linkedin.com" }),

            // UK / Ireland
            "GB" => new("en", "UK", "job", "hiring",
                null, null, null,
                new() { "indeed.co.uk", "totaljobs.com", "reed.co.uk", "cwjobs.co.uk", "monster.co.uk", "jobsite.co.uk", "linkedin.com" }),

            "IE" => new("en", "Ireland", "job", "hiring",
                null, null, null,
                new() { "indeed.ie", "irishjobs.ie", "jobs.ie", "monster.ie", "linkedin.com" }),

            // US / Canada
            "US" => new("en", "USA", "job", "hiring",
                null, null, null,
                new() { "indeed.com", "glassdoor.com", "monster.com", "ziprecruiter.com", "careerbuilder.com", "dice.com", "linkedin.com" }),

            "CA" => new("en", "Canada", "job", "hiring",
                null, null, null,
                new() { "indeed.ca", "monster.ca", "workopolis.com", "jobbank.gc.ca", "linkedin.com" }),

            // Hungary
            "HU" => new("hu", "Magyarország", "állás", "felvétel",
                new() { { "remote", "távmunka" }, { "onsite", "helyszíni" }, { "hybrid", "hibrid" } },
                new() { { "full_time", "teljes munkaidő" }, { "part_time", "részmunkaidő" }, { "contractor", "szerződés" }, { "internship", "gyakornok" } },
                new() { { "software engineer", "szoftvermérnök" }, { "developer", "fejlesztő" } },
                new() { "profession.hu", "indeed.hu", "jobline.hu", "karrieroldal.hu", "linkedin.com" }),

            // Romania
            "RO" => new("ro", "România", "loc de muncă", "angajare",
                new() { { "remote", "remote" }, { "onsite", "la fața locului" }, { "hybrid", "hibrid" } },
                new() { { "full_time", "normă întreagă" }, { "part_time", "jumătate de normă" }, { "contractor", "contract" }, { "internship", "stagiu" } },
                new() { { "software engineer", "inginer software" }, { "developer", "dezvoltator" } },
                new() { "ejobs.ro", "bestjobs.ro", "indeed.ro", "hipo.ro", "linkedin.com" }),

            // Greece
            "GR" => new("el", "Ελλάδα", "θέση εργασίας", "πρόσληψη",
                new() { { "remote", "εξ αποστάσεως" }, { "onsite", "επιτόπου" }, { "hybrid", "υβριδικό" } },
                new() { { "full_time", "πλήρης απασχόληση" }, { "part_time", "μερική απασχόληση" }, { "contractor", "σύμβαση" }, { "internship", "πρακτική" } },
                new() { { "software engineer", "μηχανικός λογισμικού" }, { "developer", "προγραμματιστής" } },
                new() { "kariera.gr", "skywalker.gr", "indeed.gr", "ergodotisi.gr", "linkedin.com" }),

            // Israel
            "IL" => new("he", "ישראל", "משרה", "גיוס",
                new() { { "remote", "מרחוק" }, { "onsite", "במשרד" }, { "hybrid", "היברידי" } },
                new() { { "full_time", "משרה מלאה" }, { "part_time", "משרה חלקית" }, { "contractor", "קבלן" }, { "internship", "התמחות" } },
                new() { { "software engineer", "מהנדס תוכנה" }, { "developer", "מפתח" } },
                new() { "drushim.co.il", "alljobs.co.il", "indeed.co.il", "jobmaster.co.il", "linkedin.com" }),

            // South Africa
            "ZA" => new("en", "South Africa", "job", "hiring",
                null, null, null,
                new() { "indeed.co.za", "careers24.com", "pnet.co.za", "jobjack.co.za", "linkedin.com" }),

            // Mexico
            "MX" => new("es", "México", "trabajo", "contratación",
                new() { { "remote", "remoto" }, { "onsite", "presencial" }, { "hybrid", "híbrido" } },
                new() { { "full_time", "tiempo completo" }, { "part_time", "medio tiempo" }, { "contractor", "contrato" }, { "internship", "prácticas" } },
                new() { { "software engineer", "ingeniero de software" }, { "developer", "desarrollador" } },
                new() { "occ.com.mx", "indeed.com.mx", "computrabajo.com.mx", "linkedin.com" }),

            // Argentina
            "AR" => new("es", "Argentina", "trabajo", "contratación",
                new() { { "remote", "remoto" }, { "onsite", "presencial" }, { "hybrid", "híbrido" } },
                new() { { "full_time", "tiempo completo" }, { "part_time", "medio tiempo" }, { "contractor", "contrato" }, { "internship", "pasantía" } },
                new() { { "software engineer", "ingeniero de software" }, { "developer", "desarrollador" } },
                new() { "zonajobs.com.ar", "indeed.com.ar", "computrabajo.com.ar", "bumeran.com.ar", "linkedin.com" }),

            // Colombia
            "CO" => new("es", "Colombia", "trabajo", "contratación",
                new() { { "remote", "remoto" }, { "onsite", "presencial" }, { "hybrid", "híbrido" } },
                new() { { "full_time", "tiempo completo" }, { "part_time", "medio tiempo" }, { "contractor", "contrato" }, { "internship", "prácticas" } },
                new() { { "software engineer", "ingeniero de software" }, { "developer", "desarrollador" } },
                new() { "elempleo.com", "indeed.com.co", "computrabajo.com.co", "linkedin.com" }),

            // Ukraine
            "UA" => new("uk", "Україна", "вакансія", "найм",
                new() { { "remote", "віддалено" }, { "onsite", "в офісі" }, { "hybrid", "гібрид" } },
                new() { { "full_time", "повний день" }, { "part_time", "неповний день" }, { "contractor", "контракт" }, { "internship", "стажування" } },
                new() { { "software engineer", "інженер-програміст" }, { "developer", "розробник" } },
                new() { "work.ua", "robota.ua", "indeed.ua", "djinni.co", "linkedin.com" }),

            // Default — no localization
            _ => null
        };
    }

    /// <summary>
    /// Returns country-specific job board domains, or a global set for unknown countries.
    /// </summary>
    private static List<string>? GetJobDomains(string? primaryCountry)
    {
        // Prioritize LinkedIn and Indeed — they have the best individual job listings
        var coreDomains = new List<string> { "linkedin.com", "indeed.com" };

        if (primaryCountry is not null)
        {
            var info = GetCountrySearchInfo(primaryCountry);
            if (info?.LocalDomains is { Count: > 0 })
            {
                // Add country-specific job boards alongside the core domains
                var combined = new List<string>(coreDomains);
                combined.AddRange(info.LocalDomains.Where(d => !coreDomains.Contains(d)));
                return combined;
            }
        }

        return coreDomains;
    }

    /// <summary>
    /// Loads search profiles from appsettings.json (SearchProfiles section).
    /// Each profile defines a job board to search (e.g., LinkedIn, Indeed).
    /// Domains and queries are adjusted for the primary country.
    /// </summary>
    private List<SearchProfile> LoadSearchProfiles(string? primaryCountry)
    {
        var section = _configuration.GetSection("SearchProfiles");
        var countryLC = (primaryCountry ?? "us").ToLowerInvariant();

        // Build country-specific Indeed domain
        string countryIndeedDomain = countryLC switch
        {
            "gb" => "uk.indeed.com",
            "us" => "www.indeed.com",
            "au" => "au.indeed.com",
            "ca" => "ca.indeed.com",
            "in" => "indeed.co.in",
            "nz" => "nz.indeed.com",
            "ie" => "ie.indeed.com",
            "za" => "za.indeed.com",
            "sg" => "sg.indeed.com",
            "hk" => "hk.indeed.com",
            "jp" => "jp.indeed.com",
            "fr" => "fr.indeed.com",
            "de" => "de.indeed.com",
            "it" => "it.indeed.com",
            "nl" => "nl.indeed.com",
            "es" => "es.indeed.com",
            "se" => "se.indeed.com",
            "no" => "no.indeed.com",
            "dk" => "dk.indeed.com",
            "pt" => "pt.indeed.com",
            "br" => "br.indeed.com",
            "mx" => "mx.indeed.com",
            "ar" => "ar.indeed.com",
            "cl" => "cl.indeed.com",
            "co" => "co.indeed.com",
            "tr" => "tr.indeed.com",
            "pl" => "pl.indeed.com",
            "cz" => "cz.indeed.com",
            "at" => "at.indeed.com",
            "ch" => "ch.indeed.com",
            "be" => "be.indeed.com",
            "lu" => "lu.indeed.com",
            _ => $"{countryLC}.indeed.com"
        };

        List<SearchProfile> profiles;

        if (!section.Exists())
        {
            // Default profiles — search across the whole web
            profiles = new List<SearchProfile>
            {
                new()
                {
                    Name = "WebJobs",
                    Enabled = true,
                    Priority = 1,
                    Domains = new List<string>(),
                    QuerySuffix = "\"hiring\" -site:linkedin.com/in -site:facebook.com -site:twitter.com -\"profile\" -\"resume\" -\"people also viewed\"",
                    MaxResults = 25
                }
            };
        }
        else
        {
            profiles = new List<SearchProfile>();
            foreach (var child in section.GetChildren())
            {
                var name = child.Key;
                var domains = child.GetSection("Domains").Get<List<string>>() ?? new();

                // Replace generic indeed.com with country-specific domain
                var adjustedDomains = domains.Select(d =>
                {
                    if (d.Equals("indeed.com", StringComparison.OrdinalIgnoreCase) ||
                        d.Equals("www.indeed.com", StringComparison.OrdinalIgnoreCase))
                        return countryIndeedDomain;
                    return d;
                }).ToList();

                var querySuffix = child.GetValue<string>("QuerySuffix") ?? "";
                // Replace domain references in query suffix
                querySuffix = querySuffix
                    .Replace("site:indeed.com", $"site:{countryIndeedDomain}")
                    .Replace("site:www.indeed.com", $"site:{countryIndeedDomain}")
                    .Replace("indeed.com", countryIndeedDomain);

                var profile = new SearchProfile
                {
                    Name = name,
                    Enabled = child.GetValue<bool>("Enabled"),
                    Priority = child.GetValue<int>("Priority"),
                    Domains = adjustedDomains,
                    QuerySuffix = querySuffix,
                    MaxResults = child.GetValue<int>("MaxResults")
                };
                profiles.Add(profile);
            }
        }

        _logger.LogInformation("Loaded {Count} search profiles for country '{Country}'",
            profiles.Count(p => p.Enabled), primaryCountry ?? "global");

        return profiles;
    }

    private class SearchProfile
    {
        public string Name { get; set; } = string.Empty;
        public bool Enabled { get; set; }
        public int Priority { get; set; }
        public List<string> Domains { get; set; } = new();
        public string QuerySuffix { get; set; } = string.Empty;
        public int MaxResults { get; set; } = 10;
    }

    // ---- Internal DTO for Tavily API response ----

    private class TavilyApiResponse
    {
        [JsonPropertyName("answer")]
        public string? Answer { get; set; }

        [JsonPropertyName("query")]
        public string? Query { get; set; }

        [JsonPropertyName("response_time")]
        public double ResponseTime { get; set; }

        [JsonPropertyName("results")]
        public List<TavilyApiResultItem>? Results { get; set; }
    }

    private class TavilyApiResultItem
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("content")]
        public string? Content { get; set; }

        [JsonPropertyName("score")]
        public double Score { get; set; }
    }

    /// <summary>
    /// Converts a two-letter country code to its English name.
    /// Used for secondary countries in multi-country searches.
    /// </summary>
    private static string? CountryCodeToName(string code)
    {
        return code.Trim().ToUpperInvariant() switch
        {
            "AF" => "Afghanistan", "AL" => "Albania", "DZ" => "Algeria",
            "AD" => "Andorra", "AO" => "Angola", "AG" => "Antigua and Barbuda",
            "AR" => "Argentina", "AM" => "Armenia", "AU" => "Australia",
            "AT" => "Austria", "AZ" => "Azerbaijan", "BS" => "Bahamas",
            "BH" => "Bahrain", "BD" => "Bangladesh", "BB" => "Barbados",
            "BY" => "Belarus", "BE" => "Belgium", "BZ" => "Belize",
            "BJ" => "Benin", "BT" => "Bhutan", "BO" => "Bolivia",
            "BA" => "Bosnia and Herzegovina", "BW" => "Botswana", "BR" => "Brazil",
            "BN" => "Brunei", "BG" => "Bulgaria", "BF" => "Burkina Faso",
            "BI" => "Burundi", "KH" => "Cambodia", "CM" => "Cameroon",
            "CA" => "Canada", "CV" => "Cape Verde", "CF" => "Central African Republic",
            "TD" => "Chad", "CL" => "Chile", "CN" => "China",
            "CO" => "Colombia", "KM" => "Comoros", "CG" => "Congo",
            "CR" => "Costa Rica", "HR" => "Croatia", "CU" => "Cuba",
            "CY" => "Cyprus", "CZ" => "Czech Republic", "DK" => "Denmark",
            "DJ" => "Djibouti", "DM" => "Dominica", "DO" => "Dominican Republic",
            "EC" => "Ecuador", "EG" => "Egypt", "SV" => "El Salvador",
            "GQ" => "Equatorial Guinea", "ER" => "Eritrea", "EE" => "Estonia",
            "SZ" => "Eswatini", "ET" => "Ethiopia", "FJ" => "Fiji",
            "FI" => "Finland", "FR" => "France", "GA" => "Gabon",
            "GM" => "Gambia", "GE" => "Georgia", "DE" => "Germany",
            "GH" => "Ghana", "GR" => "Greece", "GD" => "Grenada",
            "GT" => "Guatemala", "GN" => "Guinea", "GW" => "Guinea-Bissau",
            "GY" => "Guyana", "HT" => "Haiti", "HN" => "Honduras",
            "HU" => "Hungary", "IS" => "Iceland", "IN" => "India",
            "ID" => "Indonesia", "IR" => "Iran", "IQ" => "Iraq",
            "IE" => "Ireland", "IL" => "Israel", "IT" => "Italy",
            "CI" => "Ivory Coast", "JM" => "Jamaica", "JP" => "Japan",
            "JO" => "Jordan", "KZ" => "Kazakhstan", "KE" => "Kenya",
            "KI" => "Kiribati", "KW" => "Kuwait", "KG" => "Kyrgyzstan",
            "LA" => "Laos", "LV" => "Latvia", "LB" => "Lebanon",
            "LS" => "Lesotho", "LR" => "Liberia", "LY" => "Libya",
            "LI" => "Liechtenstein", "LT" => "Lithuania", "LU" => "Luxembourg",
            "MG" => "Madagascar", "MW" => "Malawi", "MY" => "Malaysia",
            "MV" => "Maldives", "ML" => "Mali", "MT" => "Malta",
            "MH" => "Marshall Islands", "MR" => "Mauritania", "MU" => "Mauritius",
            "MX" => "Mexico", "FM" => "Micronesia", "MD" => "Moldova",
            "MC" => "Monaco", "MN" => "Mongolia", "ME" => "Montenegro",
            "MA" => "Morocco", "MZ" => "Mozambique", "MM" => "Myanmar",
            "NA" => "Namibia", "NR" => "Nauru", "NP" => "Nepal",
            "NL" => "Netherlands", "NZ" => "New Zealand", "NI" => "Nicaragua",
            "NE" => "Niger", "NG" => "Nigeria", "KP" => "North Korea",
            "MK" => "North Macedonia", "NO" => "Norway", "OM" => "Oman",
            "PK" => "Pakistan", "PW" => "Palau", "PS" => "Palestine",
            "PA" => "Panama", "PG" => "Papua New Guinea", "PY" => "Paraguay",
            "PE" => "Peru", "PH" => "Philippines", "PL" => "Poland",
            "PT" => "Portugal", "QA" => "Qatar", "RO" => "Romania",
            "RU" => "Russia", "RW" => "Rwanda", "KN" => "Saint Kitts and Nevis",
            "LC" => "Saint Lucia", "VC" => "Saint Vincent and the Grenadines",
            "WS" => "Samoa", "SM" => "San Marino", "ST" => "Sao Tome and Principe",
            "SA" => "Saudi Arabia", "SN" => "Senegal", "RS" => "Serbia",
            "SC" => "Seychelles", "SL" => "Sierra Leone", "SG" => "Singapore",
            "SK" => "Slovakia", "SI" => "Slovenia", "SB" => "Solomon Islands",
            "SO" => "Somalia", "ZA" => "South Africa", "KR" => "South Korea",
            "SS" => "South Sudan", "ES" => "Spain", "LK" => "Sri Lanka",
            "SD" => "Sudan", "SR" => "Suriname", "SE" => "Sweden",
            "CH" => "Switzerland", "SY" => "Syria", "TW" => "Taiwan",
            "TJ" => "Tajikistan", "TZ" => "Tanzania", "TH" => "Thailand",
            "TL" => "Timor-Leste", "TG" => "Togo", "TO" => "Tonga",
            "TT" => "Trinidad and Tobago", "TN" => "Tunisia", "TR" => "Turkey",
            "TM" => "Turkmenistan", "TV" => "Tuvalu", "UG" => "Uganda",
            "UA" => "Ukraine", "AE" => "United Arab Emirates",
            "GB" => "UK", "US" => "USA", "UY" => "Uruguay",
            "UZ" => "Uzbekistan", "VU" => "Vanuatu", "VA" => "Vatican City",
            "VE" => "Venezuela", "VN" => "Vietnam", "YE" => "Yemen",
            "ZM" => "Zambia", "ZW" => "Zimbabwe",
            _ => null
        };
    }
}