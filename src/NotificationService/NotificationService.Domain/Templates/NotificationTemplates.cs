using System.Globalization;
using Banking.SharedKernel;
using NotificationService.Domain.Notifications;

namespace NotificationService.Domain.Templates;

/// <summary>The facts a template is allowed to see. Everything here is already safe to display.</summary>
/// <remarks>
/// <para><c>record</c>: an immutable data carrier with value equality, which makes template tests
/// one-liners.</para>
/// <para><b>There is no un-masked account number on this type.</b> That is the point: a template
/// cannot leak what it was never given. The masked form arrives from the integration event, which
/// was itself masked by the publishing service, so the sensitive value never enters this process.</para>
/// </remarks>
public sealed record NotificationFacts(
    string AccountNumberMasked,
    decimal Amount,
    string Currency,
    decimal? BalanceAfter = null,
    string? CounterpartyAccountMasked = null,
    string? Reference = null,
    string? FailureReason = null,
    decimal? Threshold = null);

/// <summary>Subject and body for one channel in one language.</summary>
public readonly record struct RenderedMessage(string TemplateKey, string Subject, string Body);

/// <summary>
/// Renders customer-facing text.
/// </summary>
/// <remarks>
/// <para>Kept in the DOMAIN rather than in infrastructure because the wording is a business
/// decision (what a bank is willing to say, and in which language), not a delivery detail.
/// It is a pure function of (type, channel, language, facts), so it is exhaustively unit tested
/// with no mocks.</para>
///
/// <para><b>SMS is rendered differently from e-mail on purpose.</b> A 160-character segment costs
/// money; sending an e-mail body over SMS silently triples the bill and truncates mid-word.</para>
///
/// <para>An unsupported language falls back to English rather than throwing. A customer who set an
/// exotic locale should still be told their card was declined.</para>
/// </remarks>
public static class NotificationTemplates
{
    private const string FallbackLanguage = "en";

    public static RenderedMessage Render(
        NotificationType type,
        NotificationChannel channel,
        string language,
        NotificationFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var lang = NotificationService.Domain.Preferences.NotificationPreferences.SupportedLanguages
            .Contains(language, StringComparer.OrdinalIgnoreCase)
            ? language.ToLowerInvariant()
            : FallbackLanguage;

        var templateKey = $"{type}.{channel}.{lang}".ToLowerInvariant();
        var money = Format(facts.Amount, facts.Currency);

        var (subject, longBody, shortBody) = type switch
        {
            NotificationType.DepositCompleted => (
                Localise(lang, "Deposit received", "Գումար է մուտքագրվել", "Зачисление средств"),
                $"{money} was credited to your account {facts.AccountNumberMasked}." +
                    BalanceSuffix(facts) + ReferenceSuffix(facts),
                $"Credited {money} to {facts.AccountNumberMasked}." + ShortBalance(facts)),

            NotificationType.WithdrawalCompleted => (
                Localise(lang, "Withdrawal completed", "Կանխիկացում կատարվել է", "Снятие выполнено"),
                $"{money} was debited from your account {facts.AccountNumberMasked}." +
                    BalanceSuffix(facts) + ReferenceSuffix(facts),
                $"Debited {money} from {facts.AccountNumberMasked}." + ShortBalance(facts)),

            NotificationType.WithdrawalFailed => (
                Localise(lang, "Withdrawal declined", "Կանխիկացումը մերժվել է", "Снятие отклонено"),
                $"We could not withdraw {money} from account {facts.AccountNumberMasked}. " +
                    $"Reason: {facts.FailureReason ?? "not specified"}. No money has left your account.",
                $"Declined: {money} from {facts.AccountNumberMasked}. {Short(facts.FailureReason)}"),

            NotificationType.TransferSent => (
                Localise(lang, "Transfer sent", "Փոխանցումն ուղարկվել է", "Перевод отправлен"),
                $"{money} was sent from {facts.AccountNumberMasked} to {facts.CounterpartyAccountMasked}." +
                    BalanceSuffix(facts) + ReferenceSuffix(facts),
                $"Sent {money} to {facts.CounterpartyAccountMasked}." + ShortBalance(facts)),

            NotificationType.TransferReceived => (
                Localise(lang, "Transfer received", "Փոխանցում է ստացվել", "Перевод получен"),
                $"{money} arrived in {facts.AccountNumberMasked} from {facts.CounterpartyAccountMasked}." +
                    BalanceSuffix(facts) + ReferenceSuffix(facts),
                $"Received {money} in {facts.AccountNumberMasked}." + ShortBalance(facts)),

            NotificationType.TransferFailed => (
                Localise(lang, "Transfer failed", "Փոխանցումը ձախողվել է", "Перевод не выполнен"),
                $"Your transfer of {money} from {facts.AccountNumberMasked} could not be completed. " +
                    $"Reason: {facts.FailureReason ?? "not specified"}. No money has left your account.",
                $"Transfer failed: {money}. {Short(facts.FailureReason)}"),

            NotificationType.LowBalance => (
                Localise(lang, "Low balance", "Ցածր մնացորդ", "Низкий баланс"),
                $"The available balance on {facts.AccountNumberMasked} is " +
                    $"{Format(facts.Amount, facts.Currency)}, below your alert threshold of " +
                    $"{Format(facts.Threshold ?? 0m, facts.Currency)}.",
                $"Low balance on {facts.AccountNumberMasked}: {money}."),

            NotificationType.SuspiciousActivity => (
                Localise(lang, "Unusual activity detected", "Անսովոր գործունեություն", "Подозрительная активность"),
                $"We noticed repeated failed withdrawal attempts on {facts.AccountNumberMasked}. " +
                    "If this was not you, contact us immediately.",
                $"Repeated failed attempts on {facts.AccountNumberMasked}. Contact us if not you."),

            _ => ("Account notification", $"There is an update on account {facts.AccountNumberMasked}.",
                  $"Update on {facts.AccountNumberMasked}."),
        };

        // SMS gets the short form and a hard cap; push gets the short form with the subject as title.
        var body = channel switch
        {
            NotificationChannel.Sms => Cap(shortBody, 160),
            NotificationChannel.Push => Cap(shortBody, 178),
            _ => longBody,
        };

        return new RenderedMessage(templateKey, subject, body);
    }

    private static string Format(decimal amount, string currencyCode) =>
        Currency.TryFromCode(currencyCode, out var currency)
            ? Money.Create(decimal.Round(amount, currency.MinorUnitDigits, MidpointRounding.ToEven), currency).ToString()
            : string.Create(CultureInfo.InvariantCulture, $"{amount:F2} {currencyCode}");

    private static string BalanceSuffix(NotificationFacts facts) =>
        facts.BalanceAfter is { } balance
            ? $" Your available balance is now {Format(balance, facts.Currency)}."
            : string.Empty;

    private static string ShortBalance(NotificationFacts facts) =>
        facts.BalanceAfter is { } balance ? $" Bal {Format(balance, facts.Currency)}." : string.Empty;

    private static string ReferenceSuffix(NotificationFacts facts) =>
        string.IsNullOrWhiteSpace(facts.Reference) ? string.Empty : $" Reference: {facts.Reference}.";

    private static string Short(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? string.Empty : Cap(reason, 60);

    private static string Cap(string value, int max) =>
        value.Length <= max ? value : string.Concat(value.AsSpan(0, max - 1), "…");

    private static string Localise(string language, string english, string armenian, string russian) =>
        language switch { "hy" => armenian, "ru" => russian, _ => english };
}
