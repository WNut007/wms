using System.Globalization;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace WMS.BLL.Services.Oms.Verification;

// Config section "Oms:Ai". The key belongs to the app (one key for all tenants); when it is empty
// nothing is sent anywhere and staff type slip values by hand.
public sealed class OmsAiOptions
{
    public const string SectionName = "Oms:Ai";
    public string? AnthropicApiKey { get; set; }
    public string Model { get; set; } = "claude-opus-5-5";
    public string Effort { get; set; } = "low";
}

public sealed record SlipReading(
    bool Readable, decimal? Amount, DateTime? PaidAtUtc, string? Reference, string? Bank, string? ReceiverName,
    string? ReceiverAccount, string? SenderName, decimal ConfidencePct, string? Note, string Model);

public sealed record CustomJudgement(bool Holds, string Reason, decimal ConfidencePct, string Model);

public interface IVerificationAi
{
    bool IsEnabled { get; }
    string ModelName { get; }
    Task<SlipReading> ReadSlipAsync(byte[] image, string mediaType, CancellationToken ct = default);
    // Does the order satisfy the condition (written by the shop in plain language)? Order data carries no buyer name / phone.
    Task<CustomJudgement> JudgeAsync(string condition, string orderSummary, CancellationToken ct = default);
}

public sealed class VerificationAiException : Exception
{
    public VerificationAiException(string message, Exception? inner = null) : base(message, inner) { }
}

// Claude reads the slip image and answers in a fixed JSON shape (structured output), so nothing is parsed
// out of free text. A refusal or an unreadable image is reported, never guessed.
public sealed class ClaudeVerificationAi : IVerificationAi
{
    private static readonly TimeZoneInfo Bangkok = FindBangkok();
    private readonly OmsAiOptions _options;
    private readonly ILogger<ClaudeVerificationAi> _logger;
    private readonly Lazy<AnthropicClient> _client;

    public ClaudeVerificationAi(IOptions<OmsAiOptions> options, ILogger<ClaudeVerificationAi> logger)
    {
        _options = options.Value;
        _logger = logger;
        _client = new Lazy<AnthropicClient>(() => new AnthropicClient { ApiKey = _options.AnthropicApiKey });
    }

    public bool IsEnabled => !string.IsNullOrWhiteSpace(_options.AnthropicApiKey);
    public string ModelName => _options.Model;

    private const string SlipPrompt =
        "This image should be a Thai bank transfer slip (or PromptPay receipt). Read what is printed. " +
        "Report only what you can see; use an empty string for anything not shown. Do not guess hidden digits. " +
        "amount: the transferred amount as digits with a dot for decimals, no commas or currency. " +
        "paidAt: date and time of the transfer as printed, converted to ISO 8601 'yyyy-MM-ddTHH:mm' in Thailand time; " +
        "convert Buddhist-era years (e.g. 2569) to Gregorian (2026) and Thai month names to numbers. " +
        "reference: the bank transaction reference / ref no. " +
        "bank: the sending bank short code if you can tell (KBANK, SCB, BBL, KTB, BAY, TTB, GSB, BAAC, KKP, CIMBT, UOBT, LHB, TISCO, PROMPTPAY, OTHER). " +
        "receiverAccount: the receiver account number or PromptPay ID exactly as printed, keeping masking characters like x or *. " +
        "receiverName and senderName: as printed. " +
        "readable: false when the image is not a transfer slip or is too unclear to read the amount. " +
        "confidence: 0-100, how sure you are that amount, paidAt and receiverAccount are read correctly. " +
        "note: anything suspicious (edited-looking text, mismatched fonts, a screenshot of a screenshot), else empty.";

    private static readonly Dictionary<string, JsonElement> SlipSchema = Schema(new
    {
        type = "object",
        additionalProperties = false,
        properties = new
        {
            readable = new { type = "boolean" },
            amount = new { type = "string" },
            paidAt = new { type = "string" },
            reference = new { type = "string" },
            bank = new { type = "string" },
            receiverName = new { type = "string" },
            receiverAccount = new { type = "string" },
            senderName = new { type = "string" },
            confidence = new { type = "integer" },
            note = new { type = "string" },
        },
        required = new[] { "readable", "amount", "paidAt", "reference", "bank", "receiverName", "receiverAccount", "senderName", "confidence", "note" },
    });

    private static readonly Dictionary<string, JsonElement> JudgeSchema = Schema(new
    {
        type = "object",
        additionalProperties = false,
        properties = new
        {
            holds = new { type = "boolean" },
            reason = new { type = "string" },
            confidence = new { type = "integer" },
        },
        required = new[] { "holds", "reason", "confidence" },
    });

    public async Task<SlipReading> ReadSlipAsync(byte[] image, string mediaType, CancellationToken ct = default)
    {
        var media = mediaType switch
        {
            "image/png" => MediaType.ImagePng,
            "image/webp" => MediaType.ImageWebP,
            "image/gif" => MediaType.ImageGif,
            _ => MediaType.ImageJpeg,
        };
        var json = await AskAsync(new List<BetaContentBlockParam>
        {
            new BetaImageBlockParam { Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(image), MediaType = media } },
            new BetaTextBlockParam { Text = SlipPrompt },
        }, SlipSchema, ct);

        var root = json.RootElement;
        var readable = root.GetProperty("readable").GetBoolean();
        return new SlipReading(
            readable,
            ParseAmount(Str(root, "amount")),
            ParseBangkokTime(Str(root, "paidAt")),
            Cut(Str(root, "reference"), 100),
            Cut(Str(root, "bank")?.ToUpperInvariant(), 50),
            Cut(Str(root, "receiverName"), 200),
            Cut(Str(root, "receiverAccount"), 40),
            Str(root, "senderName"),
            Math.Clamp(root.GetProperty("confidence").GetInt32(), 0, 100),
            Cut(Str(root, "note"), 400),
            _options.Model);
    }

    public async Task<CustomJudgement> JudgeAsync(string condition, string orderSummary, CancellationToken ct = default)
    {
        var json = await AskAsync(new List<BetaContentBlockParam>
        {
            new BetaTextBlockParam
            {
                Text = "You check online-shop orders before they are packed. The shop wrote this condition that an order must meet:\n" +
                       "<condition>\n" + condition + "\n</condition>\n\nThe order:\n<order>\n" + orderSummary + "\n</order>\n\n" +
                       "Answer holds=true when the order meets the condition. Give the reason in one short Thai sentence " +
                       "that a warehouse supervisor can act on. confidence 0-100.",
            },
        }, JudgeSchema, ct);
        var root = json.RootElement;
        return new CustomJudgement(root.GetProperty("holds").GetBoolean(), Cut(Str(root, "reason"), 500) ?? "",
            Math.Clamp(root.GetProperty("confidence").GetInt32(), 0, 100), _options.Model);
    }

    private async Task<JsonDocument> AskAsync(List<BetaContentBlockParam> content, Dictionary<string, JsonElement> schema, CancellationToken ct)
    {
        if (!IsEnabled) throw new VerificationAiException("ยังไม่ได้ตั้งค่า AI");
        BetaMessage response;
        try
        {
            response = await _client.Value.Beta.Messages.Create(new MessageCreateParams
            {
                Model = _options.Model,
                MaxTokens = 4096,
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(),
                Thinking = new BetaThinkingConfigAdaptive(),
                OutputConfig = new BetaOutputConfig
                {
                    Effort = _options.Effort switch { "medium" => Effort.Medium, "high" => Effort.High, _ => Effort.Low },
                    Format = new BetaJsonOutputFormat { Schema = schema },
                },
                Messages = [new BetaUserMessageParam { Content = content }],
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Verification AI call failed");
            throw new VerificationAiException("เรียก AI ไม่สำเร็จ ลองใหม่ภายหลัง", e);
        }

        if (response.StopReason == "refusal")
            throw new VerificationAiException("AI ไม่อ่านรูปนี้ ให้พนักงานกรอกข้อมูลเอง");
        var text = string.Concat(response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException e)
        {
            throw new VerificationAiException("AI ตอบกลับในรูปแบบที่อ่านไม่ได้", e);
        }
    }

    private static Dictionary<string, JsonElement> Schema(object o)
    {
        var el = JsonSerializer.SerializeToElement(o);
        return el.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;

    private static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    public static decimal? ParseAmount(string? s)
    {
        if (s is null) return null;
        var clean = new string(s.Where(c => char.IsDigit(c) || c == '.').ToArray());
        return decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0 ? Math.Round(d, 2) : null;
    }

    // "2026-12-10T14:05" in Thailand time → UTC. A Buddhist-era year that slipped through is converted.
    public static DateTime? ParseBangkokTime(string? s)
    {
        if (s is null) return null;
        string[] formats = { "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" };
        if (!DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        if (local.Year > 2400) local = local.AddYears(-543);
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Bangkok);
    }

    private static TimeZoneInfo FindBangkok()
    {
        foreach (var id in new[] { "Asia/Bangkok", "SE Asia Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (TimeZoneNotFoundException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "ICT", "ICT");
    }
}
