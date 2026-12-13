using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DynamicIsland.Services;

public enum LocalAiIntentKind
{
    Chat,
    SaveDirectNote,
    SaveLastAnswerAsNote,
    AskAboutScreen,
    StartCallRecording,
    StopCallRecording,
    AddReminder,
}

public sealed record LocalAiIntent(LocalAiIntentKind Kind, string Payload);

public static class LocalAiAssistantLogic
{
    public const string DefaultWakePhrases = "Привет Атолл, Атолл, Эй Атолл";

    private static readonly Regex NoteTagRegex = new(
        @"<note>(?<text>[\s\S]*?)</note>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ThinkBlockRegex = new(
        @"<think>[\s\S]*?</think>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DirectNoteRegex = new(
        @"^(?:пожалуйста\s+|please\s+)?(?:сделай|создай|запиши|добавь|сохрани|напиши)\s+(?:новую\s+)?(?:заметку|в\s+заметки)(?:\s*[:,\-—]|\s+что\s+|\s+о\s+том\s+что\s+|\s+)(?<text>.+)$|^(?:create|add|save|take|make)\s+(?:a\s+)?note(?:\s*[:,\-—]|\s+)(?<text>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SaveLastAnswerRegex = new(
        @"^(?:пожалуйста\s+)?(?:сохрани|запиши|добавь|перенеси)\s+(?:это|этот\s+ответ|последний\s+ответ|ответ|итог|саммари)\s+(?:в\s+заметки|как\s+заметку|в\s+заметку)[\s\.!]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ScreenIntentRegex = new(
        @"(?:что\s+(?:сейчас\s+)?(?:у\s+меня\s+)?на\s+экране|посмотри\s+на\s+экран|помоги\s+(?:мне\s+)?(?:с\s+тем[\s,]+что\s+)?(?:на\s+экране|с\s+экраном)|прочитай\s+экран|объясни\s+(?:что\s+)?на\s+экране|разбери\s+(?:что\s+)?на\s+экране|what(?:'s| is)\s+on\s+(?:my\s+)?screen|help\s+(?:me\s+)?with\s+(?:my\s+)?screen)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex StartCallRegex = new(
        @"^(?:пожалуйста\s+)?(?:начни|запусти|включи|старт)\s+(?:запись|расшифровку|транскрибацию)\s+(?:звонка|разговора|встречи)[\s\.!]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex StopCallRegex = new(
        @"^(?:пожалуйста\s+)?(?:останови|заверши|выключи|стоп)\s+(?:запись|расшифровку|транскрибацию)(?:\s+(?:звонка|разговора|встречи))?[\s\.!]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ReminderRegex = new(
        @"^(?:пожалуйста\s+)?(?:напомни(?:\s+мне)?|поставь\s+напоминание|создай\s+напоминание|добавь\s+напоминание)(?:\s*[:,\-—]|\s+)(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string BuildSystemPrompt(bool voiceMode, IReadOnlyList<Note>? recentNotes = null)
    {
        var prompt =
            "Ты — локальный голосовой и текстовый помощник внутри Atoll на Windows. Отвечай на русском языке ясно, точно и по делу.\n" +
            "Возможности, которые действительно поддерживает Atoll:\n" +
            "1. Помощь с тем, что на экране (если к сообщению приложен скриншот или OCR-текст экрана, опирайся на них).\n" +
            "2. Создание заметок: ТОЛЬКО когда пользователь явно просит создать, записать или сохранить заметку (например, «сделай заметку», «запиши в заметки», «сохрани заметку»), добавь в ответ блок <note>готовый текст заметки</note>. Можно добавить несколько блоков <note>, если просят несколько заметок. Не добавляй <note> без просьбы пользователя.\n" +
            "3. Расшифровка и саммари звонков.\n" +
            "Не придумывай действия в Windows, которые не выполнял.";

        if (voiceMode)
            prompt += "\nПользователь обратился голосом: отвечай кратко и естественно (обычно 1–4 предложения, без лишнего форматирования), чтобы ответ было приятно слушать.";

        if (recentNotes is { Count: > 0 })
        {
            var preview = recentNotes.Take(5).Select(n =>
            {
                var line = Regex.Replace(n.Text ?? "", @"\s+", " ").Trim();
                if (line.Length > 140) line = line[..140] + "…";
                return $"- [{n.Created:dd.MM HH:mm}] {line}";
            });
            prompt += "\n\nПоследние заметки пользователя (для контекста, если он спрашивает о своих заметках):\n" + string.Join("\n", preview);
        }

        return prompt;
    }

    public static LocalAiIntent DetectLocalIntent(string input)
    {
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0) return new LocalAiIntent(LocalAiIntentKind.Chat, "");

        if (StartCallRegex.IsMatch(trimmed))
            return new LocalAiIntent(LocalAiIntentKind.StartCallRecording, "");

        if (StopCallRegex.IsMatch(trimmed))
            return new LocalAiIntent(LocalAiIntentKind.StopCallRecording, "");

        if (SaveLastAnswerRegex.IsMatch(trimmed))
            return new LocalAiIntent(LocalAiIntentKind.SaveLastAnswerAsNote, "");

        var reminderMatch = ReminderRegex.Match(trimmed);
        if (reminderMatch.Success)
            return new LocalAiIntent(LocalAiIntentKind.AddReminder, reminderMatch.Groups["rest"].Value.Trim());

        var directNote = DirectNoteRegex.Match(trimmed);
        if (directNote.Success)
        {
            var noteText = directNote.Groups["text"].Value.Trim();
            // If user refers to context ("по нашему разговору", "из экрана", "по звонку"), let the LLM compose the note via <note> tag.
            if (noteText.Length > 0 && !LooksLikeContextReference(noteText))
                return new LocalAiIntent(LocalAiIntentKind.SaveDirectNote, noteText);
        }

        if (ScreenIntentRegex.IsMatch(trimmed))
            return new LocalAiIntent(LocalAiIntentKind.AskAboutScreen, trimmed);

        return new LocalAiIntent(LocalAiIntentKind.Chat, trimmed);
    }

    private static bool LooksLikeContextReference(string text)
    {
        var lower = text.ToLowerInvariant();
        return lower.StartsWith("по ") ||
               lower.StartsWith("из ") ||
               lower.StartsWith("про ") ||
               lower.StartsWith("о ") ||
               lower.StartsWith("об ") ||
               lower.Contains("этого") ||
               lower.Contains("этом") ||
               lower.Contains("разговор") ||
               lower.Contains("звонк") ||
               lower.Contains("экран") ||
               lower.Contains("выше") ||
               lower.Contains("саммари") ||
               lower.Contains("summary");
    }

    public static (string CleanReply, IReadOnlyList<string> Notes) ExtractNotesFromReply(string reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return ("", []);
        var notes = new List<string>();
        var cleaned = NoteTagRegex.Replace(reply, match =>
        {
            var content = match.Groups["text"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(content))
                notes.Add(content);
            return "";
        });
        cleaned = Regex.Replace(cleaned, @"\n{3,}", "\n\n").Trim();
        if (cleaned.Length == 0 && notes.Count > 0)
            cleaned = notes.Count == 1 ? "Заметка сохранена." : $"Сохранено заметок: {notes.Count}.";
        return (cleaned, notes);
    }

    public static string StripReasoningTags(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return ThinkBlockRegex.Replace(text, "").Trim();
    }

    public static string CleanForSpeech(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = ThinkBlockRegex.Replace(text, " ");
        s = NoteTagRegex.Replace(s, " ");
        // Replace markdown links [label](url) with just label
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
        // Remove fenced code blocks' triple backticks (keep short inline words, avoid reading raw symbols)
        s = Regex.Replace(s, @"```[\s\S]*?```", " код в чате. ");
        s = Regex.Replace(s, @"[`*_#>~|]+", " ");
        s = Regex.Replace(s, @"https?://\S+", " ссылка ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (s.Length > 1200) s = s[..1200] + "…";
        return s;
    }

    /// <summary>
    /// Cleans Markdown syntax (**bold**, ### headers, * bullets, <think>, <note>) so saved notes
    /// and desktop note widgets look crisp and readable without raw asterisks.
    /// </summary>
    public static string CleanForNote(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = ThinkBlockRegex.Replace(text, "");
        s = NoteTagRegex.Replace(s, m => m.Groups["text"].Value);
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        // Strip heading markers (#, ##, ###)
        s = Regex.Replace(s, @"(?m)^\s*#{1,6}\s+", "");
        // Replace markdown list bullets (* item / - item) with clean bullet dot
        s = Regex.Replace(s, @"(?m)^\s*[\*\-]\s+", "• ");
        // Strip bold/italic/inline-code markers while preserving text inside
        s = Regex.Replace(s, @"\*\*(.+?)\*\*", "$1");
        s = Regex.Replace(s, @"__(.+?)__", "$1");
        s = Regex.Replace(s, @"`([^`]+)`", "$1");
        // Clean markdown links [label](url) -> label (url)
        s = Regex.Replace(s, @"\[([^\]]+)\]\((https?://[^)]+)\)", "$1 ($2)");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    /// <summary>
    /// Extracts (When, Title) from a natural-language reminder phrase like "завтра в 10 позвонить врачу"
    /// or "через 20 минут выключить плиту" using Atoll's CalendarService.ParseWhen.
    /// </summary>
    public static (DateTime? When, string Title) TryParseReminderPhrase(string phrase, DateTime now)
    {
        var text = (phrase ?? "").Trim().TrimEnd('.', '!', '?');
        if (text.Length == 0) return (null, "");

        // Try splitting time expressions at the start or end
        var patterns = new[]
        {
            @"^(?<when>(?:через\s+\d+\s+\S+(?:\s+\d+\s+\S+)?|(?:сегодня|завтра|послезавтра)(?:\s+в\s+\d{1,2}(?::\d{2})?|\s+\d{1,2}:\d{2})?|\d{1,2}\.\d{1,2}(?:\.\d{2,4})?(?:\s+в\s+\d{1,2}(?::\d{2})?|\s+\d{1,2}:\d{2})?|в\s+\d{1,2}(?::\d{2})?|\d{1,2}:\d{2}))[\s,\-—]+(?<title>.+)$",
            @"^(?<title>.+?)[\s,\-—]+(?<when>(?:через\s+\d+\s+\S+(?:\s+\d+\s+\S+)?|(?:сегодня|завтра|послезавтра)(?:\s+в\s+\d{1,2}(?::\d{2})?|\s+\d{1,2}:\d{2})?|\d{1,2}\.\d{1,2}(?:\.\d{2,4})?(?:\s+в\s+\d{1,2}(?::\d{2})?|\s+\d{1,2}:\d{2})?|в\s+\d{1,2}(?::\d{2})?|\d{1,2}:\d{2}))$",
        };

        foreach (var pat in patterns)
        {
            var m = Regex.Match(text, pat, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!m.Success) continue;
            var rawWhen = Regex.Replace(m.Groups["when"].Value.Trim(), @"\bв\s+", "", RegexOptions.IgnoreCase);
            var parsed = CalendarService.ParseWhen(rawWhen, now);
            var title = m.Groups["title"].Value.Trim();
            if (parsed != null && title.Length > 0)
                return (parsed, char.ToUpper(title[0]) + title[1..]);
        }

        // Fallback: try parsing the whole string with CalendarService.ParseWhen
        var fallback = CalendarService.ParseWhen(Regex.Replace(text, @"\bв\s+", "", RegexOptions.IgnoreCase), now);
        return (fallback, text);
    }

    private static readonly Regex GreetingCommaRegex = new(
        @"\b(привет|эй|слушай|ок|окей|hey|hi|ok|okay)\s*,\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<string> ParseWakePhrases(string? configured)
    {
        var source = string.IsNullOrWhiteSpace(configured) ? DefaultWakePhrases : configured;
        var prepared = GreetingCommaRegex.Replace(source, "$1 ");
        var items = prepared
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizePhrase)
            .Where(p => p.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return items.Count > 0 ? items : ["привет атолл", "атолл", "эй атолл"];
    }

    public sealed record WakeCommandMatch(bool Matched, string MatchedPhrase, string InlineCommand);

    public static bool MatchesWakePhrase(string? recognized, IReadOnlyList<string> wakePhrases) =>
        ExtractWakeCommand(recognized, wakePhrases).Matched;

    public static WakeCommandMatch ExtractWakeCommand(string? recognized, IReadOnlyList<string> wakePhrases)
    {
        var raw = (recognized ?? "").Trim();
        var norm = NormalizePhrase(raw);
        if (norm.Length == 0) return new WakeCommandMatch(false, "", "");

        // Rejoin common Whisper splits of "Атолл" ("а тол" -> "атол", "о тол" -> "отол")
        var collapsed = Regex.Replace(norm, @"\b[ао]\s+тол[лаеуь]?\b", "атолл");

        // Expand configured phrases with common Whisper phonetic spellings of "Атолл"
        var candidates = new List<string>();
        foreach (var phrase in wakePhrases)
        {
            var target = NormalizePhrase(phrase);
            if (target.Length == 0) continue;
            candidates.Add(target);
            if (target.Contains("атолл", StringComparison.Ordinal))
            {
                foreach (var variant in new[] { "атол", "отол", "отолл", "оттол", "атоль", "атола", "атолу", "атолле", "atoll", "atol" })
                    candidates.Add(target.Replace("атолл", variant));
            }
        }

        // 1. Direct word-boundary match (longest phrases first: "привет атолл" before "атолл")
        foreach (var candidate in candidates.Distinct().OrderByDescending(c => c.Length))
        {
            int idx = collapsed.IndexOf(candidate, StringComparison.Ordinal);
            if (idx < 0) continue;
            if (idx > 0 && collapsed[idx - 1] != ' ') continue;
            int end = idx + candidate.Length;
            if (end < collapsed.Length && collapsed[end] != ' ') continue;

            var tail = end < collapsed.Length ? collapsed[end..].Trim() : "";
            return new WakeCommandMatch(true, candidate, tail);
        }

        // 2. Fuzzy token match (1-edit tolerance for 5+ letter wake words like "атолл" -> "артол", "атом" after greeting)
        var words = collapsed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var phrase in wakePhrases.Select(NormalizePhrase).Where(p => p.Length > 0).OrderByDescending(p => p.Length))
        {
            var pWords = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (pWords.Length == 0 || pWords.Length > words.Length) continue;
            for (int start = 0; start <= words.Length - pWords.Length; start++)
            {
                bool allMatch = true;
                for (int k = 0; k < pWords.Length; k++)
                {
                    if (!WordsFuzzyMatch(words[start + k], pWords[k], allowSingleCharSub: pWords.Length >= 2))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (!allMatch) continue;
                var tail = string.Join(" ", words.Skip(start + pWords.Length));
                return new WakeCommandMatch(true, phrase, tail);
            }
        }

        return new WakeCommandMatch(false, "", "");
    }

    private static bool WordsFuzzyMatch(string heard, string target, bool allowSingleCharSub)
    {
        if (heard == target) return true;
        if (target.Length < 4 || heard.Length < 4) return false;
        int maxDist = (target.Length >= 5 && allowSingleCharSub) ? 2 : 1;
        // For single-word triggers like "атолл", keep distance strict (<= 1) to avoid false positives
        if (!allowSingleCharSub && Math.Abs(heard.Length - target.Length) > 1) return false;
        return Levenshtein(heard, target) <= maxDist;
    }

    private static int Levenshtein(string a, string b)
    {
        int n = a.Length, m = b.Length;
        var dp = new int[m + 1];
        for (int j = 0; j <= m; j++) dp[j] = j;
        for (int i = 1; i <= n; i++)
        {
            int prev = dp[0];
            dp[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int temp = dp[j];
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[j] = Math.Min(Math.Min(dp[j] + 1, dp[j - 1] + 1), prev + cost);
                prev = temp;
            }
        }
        return dp[m];
    }

    internal static string NormalizePhrase(string text)
    {
        var cleaned = Regex.Replace(text.ToLowerInvariant().Replace('ё', 'е'), @"[^\p{L}\p{N}\s]+", " ");
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    public static IReadOnlyList<string> SplitTextForProofreading(string text, int maxChunkLength = 4200)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0) return [];
        if (trimmed.Length <= maxChunkLength) return [trimmed];

        var chunks = new List<string>();
        var current = new System.Text.StringBuilder();
        var paragraphs = trimmed.Split(["\r\n\r\n", "\n\n", "\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        foreach (var para in paragraphs)
        {
            var p = para.Trim();
            if (p.Length == 0) continue;
            if (current.Length > 0 && current.Length + p.Length + 2 > maxChunkLength)
            {
                chunks.Add(current.ToString().Trim());
                current.Clear();
            }
            if (p.Length > maxChunkLength)
            {
                for (int i = 0; i < p.Length; i += maxChunkLength)
                {
                    int len = Math.Min(maxChunkLength, p.Length - i);
                    chunks.Add(p.Substring(i, len).Trim());
                }
            }
            else
            {
                if (current.Length > 0) current.Append("\n\n");
                current.Append(p);
            }
        }
        if (current.Length > 0) chunks.Add(current.ToString().Trim());
        return chunks;
    }

    /// <summary>
    /// Scales a screenshot to fit within maxDimension and encodes as JPEG base64 for local vision models.
    /// </summary>
    public static string EncodeBitmapForVision(BitmapSource bitmap, int maxDimension = 1280, int jpegQuality = 82)
    {
        BitmapSource prepared = bitmap;
        int longest = Math.Max(bitmap.PixelWidth, bitmap.PixelHeight);
        if (longest > maxDimension && longest > 0)
        {
            double scale = (double)maxDimension / longest;
            var scaled = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            scaled.Freeze();
            prepared = scaled;
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 40, 95) };
        encoder.Frames.Add(BitmapFrame.Create(prepared));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return Convert.ToBase64String(ms.ToArray());
    }
}
