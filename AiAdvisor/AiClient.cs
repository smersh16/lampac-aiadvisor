using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AiAdvisor;

public class AiOutcome
{
    public bool Ok;
    public string Error;
    public string Taste = string.Empty;
    public string[] Titles = Array.Empty<string>();
    public int[] Ids = Array.Empty<int>();
    public string Source = "new"; // new | cache | interval
}

/// <summary>
/// Запросы к GigaChat (Сбер) для необязательного ИИ-подбора. Настройки лежат на сервере:
///   database/aiadvisor/ai.json  — { "auth_key": "...", "model": "GigaChat-3-Ultra", "scope": "GIGACHAT_API_PERS", "enabled": true }
///   database/aiadvisor/ca.pem   — корневой и промежуточный сертификаты НУЦ Минцифры (PEM)
/// Проверка TLS не отключается: цепочка сервера проверяется по сертификатам из ca.pem.
/// Ключ и токен нигде не логируются и в браузер не передаются.
/// </summary>
public static class AiClient
{
    const string OAuthUrl = "https://ngw.devices.sberbank.ru:9443/api/v2/oauth";
    const string ChatUrl = "https://api.giga.chat/v1/chat/completions";

    static readonly string confPath = Path.Combine("database", "aiadvisor", "ai.json");
    static readonly string caPath = Path.Combine("database", "aiadvisor", "ca.pem");

    static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
    static readonly TimeSpan ErrorBackoff = TimeSpan.FromMinutes(10);

    // тариф Freemium: генерация в один поток
    static readonly SemaphoreSlim gate = new(1, 1);

    static readonly ConcurrentDictionary<string, (string hash, DateTime at, AiOutcome result)> cache = new();
    static readonly ConcurrentDictionary<string, (DateTime at, string code)> failures = new();

    // не чаще одного реального обращения к ИИ на пользователя и категорию (защита лимита токенов)
    static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(10);
    static readonly ConcurrentDictionary<string, DateTime> lastCall = new();

    static HttpClient http;
    static DateTime httpStamp;
    static string token;
    static DateTime tokenUntil;

    public static async Task<AiOutcome> Recommend(string key, string cat, List<string> historyLines, List<string> skipLines, string rules = "", List<string> seenLines = null)
    {
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(cat + "\n" + string.Join("\n", historyLines) + "\n--\n" + rules + (seenLines != null && seenLines.Count > 0 ? "\n#seen" : ""))));

        if (cache.TryGetValue(key, out var hit) && hit.hash == hash && DateTime.UtcNow - hit.at < CacheTtl)
            return Copy(hit.result, "cache");

        if (failures.TryGetValue(key, out var failed) && DateTime.UtcNow - failed.at < ErrorBackoff)
            return Fail(failed.code);

        // история изменилась, но недавно уже считали: отдаём прежний ответ, новый посчитается позже
        if (cache.TryGetValue(key, out var previous) && lastCall.TryGetValue(key, out var called) && DateTime.UtcNow - called < MinInterval)
            return Copy(previous.result, "interval");

        var conf = LoadConf();
        if (conf == null)
            return Fail("not_configured");

        if (conf.Value<bool?>("enabled") == false)
            return Fail("disabled");

        // очередь к ИИ (один поток): ждём не дольше 30 секунд, потом отвечаем «занято», клиент повторит позже
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(30)))
            return Fail("busy");

        try
        {
            // пока ждали очередь, другой запрос мог уже посчитать то же самое
            if (cache.TryGetValue(key, out hit) && hit.hash == hash && DateTime.UtcNow - hit.at < CacheTtl)
                return Copy(hit.result, "cache");

            var client = GetClient();
            if (client == null)
                return Remember(key, Fail("no_certificates"));

            lastCall[key] = DateTime.UtcNow;
            string answer = await Ask(client, conf, Prompt(cat, historyLines, skipLines, rules, seenLines));
            var result = Parse(answer);

            if (!result.Ok)
                return Remember(key, result);

            cache[key] = (hash, DateTime.UtcNow, result);
            failures.TryRemove(key, out _);
            Prune();
            return result;
        }
        catch (AiException e)
        {
            return Remember(key, Fail(e.Code));
        }
        catch
        {
            return Remember(key, Fail("network"));
        }
        finally
        {
            gate.Release();
        }
    }

    static AiOutcome Remember(string key, AiOutcome result)
    {
        failures[key] = (DateTime.UtcNow, result.Error ?? "error");
        return result;
    }

    // словари не растут бесконечно: устаревшие записи удаляются
    static void Prune()
    {
        if (cache.Count < 200)
            return;

        foreach (var pair in cache)
        {
            if (DateTime.UtcNow - pair.Value.at > CacheTtl)
            {
                cache.TryRemove(pair.Key, out _);
                lastCall.TryRemove(pair.Key, out _);
            }
        }
    }

    static AiOutcome Copy(AiOutcome r, string source) => new AiOutcome { Ok = r.Ok, Error = r.Error, Taste = r.Taste, Titles = r.Titles, Ids = r.Ids, Source = source };

    static AiOutcome Fail(string code) => new AiOutcome { Ok = false, Error = code };

    class AiException : Exception
    {
        public string Code;
        public AiException(string code) : base(code) { Code = code; }
    }

    static JObject LoadConf()
    {
        try
        {
            if (!System.IO.File.Exists(confPath))
                return null;

            var conf = JObject.Parse(System.IO.File.ReadAllText(confPath, Encoding.UTF8));
            return string.IsNullOrWhiteSpace(conf.Value<string>("auth_key")) ? null : conf;
        }
        catch
        {
            return null;
        }
    }

    // Сколько названий просим у ИИ: большая часть предложений отсеивается как уже виденное, запас нужен для ряда.
    // Каждое название при проверке в TMDB стоит до двух запросов (tv и movie), а у аккаунта лимит запросов в час: не раздувать.
    const int TitlesAsked = 45;

    static string Prompt(string cat, List<string> historyLines, List<string> skipLines, string rules, List<string> seenLines = null)
    {
        string requirements = string.IsNullOrEmpty(rules) ? string.Empty : "Обязательные требования пользователя: " + rules + ". ";

        string skip = skipLines.Count == 0 ? string.Empty
            : "Пользователю не интересно или он бросил (учти это при определении вкуса и не предлагай такое и похожее):\n"
              + string.Join("\n", skipLines) + "\n\n";

        string seen = seenLines == null || seenLines.Count == 0 ? string.Empty
            : "Уже знакомо пользователю (не предлагай эти названия; «понравилось» учитывай при определении вкуса, «не досмотрел» считай слабым сигналом не в пользу):\n"
              + string.Join("\n", seenLines) + "\n\n";

        return "История просмотров пользователя (категория: " + cat + "):\n" + string.Join("\n", historyLines) + "\n\n"
            + skip
            + seen
            + "Учитывай жанры, режиссёров, актёров, страну и студию, рейтинг, ключевые слова и сюжет: "
            + "найди общее среди понравившегося и среди того, что не зашло. "
            + "Сначала в 2-3 предложениях, начиная со слова ВКУС:, опиши вкус пользователя (одной строкой). "
            + requirements
            + "Затем предложи " + TitlesAsked + " названий, которые могут понравиться, включая малоизвестные, "
            + "но строго не из истории и не из списков выше: ни одно предложенное название не должно в них встречаться, даже в другом переводе. "
            + "Каждое название с новой строки в формате: Название (год). "
            + "Названия на русском, если есть общеизвестный перевод.";
    }

    static async Task<string> Ask(HttpClient client, JObject conf, string prompt, string system = null, Action<JObject> tune = null)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string bearer = await GetToken(client, conf);

            var payload = new JObject
            {
                ["model"] = conf.Value<string>("model") ?? "GigaChat-3-Ultra",
                ["temperature"] = 0.3,
                ["max_tokens"] = 3000,
                ["messages"] = new JArray
                {
                    new JObject { ["role"] = "system", ["content"] = system ?? "Ты эксперт по кино и сериалам. Отвечай обычным текстом по строкам, без JSON и без вступлений." },
                    new JObject { ["role"] = "user", ["content"] = prompt }
                }
            };

            tune?.Invoke(payload);

            using var req = new HttpRequestMessage(HttpMethod.Post, ChatUrl);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");

            using var resp = await client.SendAsync(req);
            string body = await resp.Content.ReadAsStringAsync();

            if ((int)resp.StatusCode == 401 && attempt == 0)
            {
                token = null;
                continue;
            }

            if (!resp.IsSuccessStatusCode)
                throw new AiException("http_" + (int)resp.StatusCode);

            var json = JObject.Parse(body);
            string text = json["choices"]?[0]?["message"]?.Value<string>("content");
            if (string.IsNullOrWhiteSpace(text))
                throw new AiException("empty");

            return text;
        }

        throw new AiException("auth");
    }

    // ---- режим «выбор по id»: ИИ получает список кандидатов плагина и возвращает id самых подходящих ----
    const int PickCount = 20;

    static readonly JObject PickSchema = JObject.Parse("{\"type\":\"object\",\"properties\":{\"ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"}}},\"required\":[\"ids\"]}");

    public static async Task<AiOutcome> Pick(string key, string cat, List<string> historyLines, List<string> poolLines, HashSet<int> poolIds, string rules = "")
    {
        key = "pick|" + key;
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(cat + "\n" + string.Join("\n", historyLines) + "\n--\n" + string.Join("\n", poolLines) + "\n--\n" + rules)));

        if (cache.TryGetValue(key, out var hit) && hit.hash == hash && DateTime.UtcNow - hit.at < CacheTtl)
            return Copy(hit.result, "cache");

        if (failures.TryGetValue(key, out var failed) && DateTime.UtcNow - failed.at < ErrorBackoff)
            return Fail(failed.code);

        // список кандидатов меняется чаще истории: недавний ответ отдаём без нового обращения к ИИ
        if (cache.TryGetValue(key, out var previous) && lastCall.TryGetValue(key, out var called) && DateTime.UtcNow - called < MinInterval)
            return Copy(previous.result, "interval");

        var conf = LoadConf();
        if (conf == null)
            return Fail("not_configured");

        if (conf.Value<bool?>("enabled") == false)
            return Fail("disabled");

        if (!await gate.WaitAsync(TimeSpan.FromSeconds(30)))
            return Fail("busy");

        try
        {
            if (cache.TryGetValue(key, out hit) && hit.hash == hash && DateTime.UtcNow - hit.at < CacheTtl)
                return Copy(hit.result, "cache");

            var client = GetClient();
            if (client == null)
                return Remember(key, Fail("no_certificates"));

            lastCall[key] = DateTime.UtcNow;
            string prompt = PickPrompt(cat, historyLines, poolLines, rules);
            string system = "Ты помощник по подбору кино и сериалов. Отвечай только JSON-массивом чисел, без пояснений.";

            string answer;
            try
            {
                // строгая схема ответа; если GigaChat её не принял (ошибка 4xx), повторяем без схемы и разбираем текст
                answer = await Ask(client, conf, prompt, system, p =>
                {
                    p["temperature"] = 0.0;
                    p["max_tokens"] = 600;
                    p["response_format"] = new JObject { ["type"] = "json_schema", ["schema"] = PickSchema.DeepClone(), ["strict"] = true };
                });
            }
            catch (AiException e) when (e.Code == "http_400" || e.Code == "http_422")
            {
                answer = await Ask(client, conf, prompt, system, p =>
                {
                    p["temperature"] = 0.0;
                    p["max_tokens"] = 600;
                });
            }

            var result = ParsePick(answer, poolIds);
            if (!result.Ok)
                return Remember(key, result);

            cache[key] = (hash, DateTime.UtcNow, result);
            failures.TryRemove(key, out _);
            Prune();
            return result;
        }
        catch (AiException e)
        {
            return Remember(key, Fail(e.Code));
        }
        catch
        {
            return Remember(key, Fail("network"));
        }
        finally
        {
            gate.Release();
        }
    }

    static string PickPrompt(string cat, List<string> historyLines, List<string> poolLines, string rules)
    {
        string requirements = string.IsNullOrEmpty(rules) ? string.Empty : "Обязательные требования пользователя: " + rules + ". ";

        return "История просмотров пользователя (категория: " + cat + "):\n" + string.Join("\n", historyLines) + "\n\n"
            + "Кандидаты (id | название (год) | жанры):\n" + string.Join("\n", poolLines) + "\n\n"
            + requirements
            + "Выбери из кандидатов " + PickCount + " самых подходящих этому пользователю, расставь от лучшего к худшему. "
            + "Старайся не брать подряд тайтлы одного жанра и студии. Используй только id из списка, каждый id не более одного раза. "
            + "Ответ: JSON-массив id, без пояснений.";
    }

    // Принимаем объект {"ids":[...]} или просто массив; id вне списка кандидатов и повторы отбрасываются
    static AiOutcome ParsePick(string text, HashSet<int> poolIds)
    {
        JArray arr = null;

        try
        {
            var token = JToken.Parse(text);
            arr = token as JArray ?? (token as JObject)?["ids"] as JArray;
        }
        catch
        {
            // не JSON целиком: ищем массив в тексте
        }

        if (arr == null)
        {
            var m = Regex.Match(text, @"\[[^\]]*\]");
            if (m.Success)
            {
                try { arr = JArray.Parse(m.Value); }
                catch { arr = null; }
            }
        }

        if (arr == null)
            return Fail("parse");

        var ids = new List<int>();
        foreach (var item in arr)
        {
            int id;
            if (item.Type == JTokenType.Integer)
                id = item.Value<int>();
            else if (!int.TryParse(item.ToString(), out id))
                continue;

            if (poolIds.Contains(id) && !ids.Contains(id))
                ids.Add(id);
        }

        // меньше пяти допустимых id: ответ не годится, клиент оставит локальный подбор
        if (ids.Count < 5)
            return Fail("parse");

        return new AiOutcome { Ok = true, Ids = ids.Take(PickCount).ToArray() };
    }

    static async Task<string> GetToken(HttpClient client, JObject conf)
    {
        if (token != null && DateTime.UtcNow < tokenUntil)
            return token;

        using var req = new HttpRequestMessage(HttpMethod.Post, OAuthUrl);
        req.Headers.TryAddWithoutValidation("Authorization", "Basic " + conf.Value<string>("auth_key"));
        req.Headers.TryAddWithoutValidation("RqUID", Guid.NewGuid().ToString());
        req.Headers.Accept.ParseAdd("application/json");
        req.Content = new StringContent("scope=" + (conf.Value<string>("scope") ?? "GIGACHAT_API_PERS"), Encoding.UTF8);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");

        using var resp = await client.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();

        if (!resp.IsSuccessStatusCode)
            throw new AiException("oauth_" + (int)resp.StatusCode);

        var json = JObject.Parse(body);
        string value = json.Value<string>("access_token");
        if (string.IsNullOrEmpty(value))
            throw new AiException("oauth_empty");

        long expires = json.Value<long?>("expires_at") ?? 0;
        DateTime until = expires > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(expires).UtcDateTime.AddMinutes(-3) : DateTime.UtcNow.AddMinutes(25);
        if (until < DateTime.UtcNow.AddMinutes(1))
            until = DateTime.UtcNow.AddMinutes(25);

        token = value;
        tokenUntil = until;
        return token;
    }

    // Клиент с проверкой цепочки по сертификатам Минцифры из ca.pem; пересоздаётся при смене файла
    static HttpClient GetClient()
    {
        if (!System.IO.File.Exists(caPath))
            return null;

        DateTime stamp = System.IO.File.GetLastWriteTimeUtc(caPath);
        if (http != null && stamp == httpStamp)
            return http;

        var certs = new X509Certificate2Collection();
        certs.ImportFromPemFile(caPath);
        if (certs.Count == 0)
            return null;

        var roots = new X509Certificate2Collection();
        var others = new X509Certificate2Collection();
        foreach (var c in certs)
        {
            if (c.Subject == c.Issuer) roots.Add(c);
            else others.Add(c);
        }

        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (message, cert, chain, errors) =>
            {
                if (errors == SslPolicyErrors.None)
                    return true;

                // имя узла должно совпадать; допускаем только недоверенную цепочку
                if (cert == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                    return false;

                using var custom = new X509Chain();
                custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                custom.ChainPolicy.CustomTrustStore.AddRange(roots);
                custom.ChainPolicy.ExtraStore.AddRange(others);
                custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;

                if (chain != null)
                {
                    foreach (var element in chain.ChainElements)
                        custom.ChainPolicy.ExtraStore.Add(element.Certificate);
                }

                return custom.Build(cert);
            }
        };

        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
        httpStamp = stamp;
        token = null;
        return http;
    }

    static AiOutcome Parse(string text)
    {
        string taste = string.Empty;
        var titles = new List<string>();

        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("ВКУС", StringComparison.OrdinalIgnoreCase))
            {
                int colon = line.IndexOf(':');
                taste = (colon >= 0 ? line.Substring(colon + 1) : line).Trim();
                continue;
            }

            line = Regex.Replace(line, @"^\s*(\d+[.)]|[-*•])\s*", string.Empty);
            if (Regex.IsMatch(line, @"\(\d{4}\)") && line.Length <= 150)
                titles.Add(line);
        }

        if (titles.Count == 0)
            return Fail("parse");

        if (taste.Length > 600)
            taste = taste.Substring(0, 600);

        return new AiOutcome { Ok = true, Taste = taste, Titles = titles.Take(50).ToArray() };
    }
}
