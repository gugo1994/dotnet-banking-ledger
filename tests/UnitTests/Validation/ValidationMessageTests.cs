using AccountLedgerService.Api.Requests;
using FluentValidation;
using NotificationService.Api.Requests;
using Xunit;

namespace UnitTests.Validation;

/// <summary>
/// REGRESSION TESTS for a bug that shipped in three validators at once.
/// </summary>
/// <remarks>
/// <para>FluentValidation has two <c>WithMessage</c> overloads. The one taking a lambda is handed
/// <b>the instance being validated</b>, not the property value — so
/// <c>WithMessage(c =&gt; $"'{c}' is not a supported currency")</c> renders the entire request
/// object into a customer-facing error string:</para>
/// <code>
/// "'AmountRequest { Amount = 10.00, Currency = XYZ, ExternalReference = , Description =  }'
///  is not a supported ISO-4217 currency code."
/// </code>
/// <para>Ugly here, and genuinely dangerous on any request that carries something sensitive: the
/// caller's whole payload is reflected back inside an error message that gets logged, shown in a
/// UI and possibly forwarded. The fix is the <c>{PropertyValue}</c> placeholder.</para>
/// <para>These tests assert the SHAPE of the message rather than its exact wording, so they keep
/// working when the copy changes but fail again if the lambda overload comes back.</para>
/// </remarks>
public sealed class ValidationMessageTests
{
    private static string SingleErrorFor<T>(IValidator<T> validator, T instance, string propertyPrefix)
    {
        var result = validator.Validate(instance);
        Assert.False(result.IsValid);

        var failure = Assert.Single(
            result.Errors, e => e.PropertyName.StartsWith(propertyPrefix, StringComparison.Ordinal));
        return failure.ErrorMessage;
    }

    [Fact]
    public void An_unsupported_currency_names_the_currency_not_the_whole_request()
    {
        var message = SingleErrorFor(
            new AmountRequestValidator(),
            new AmountRequest(10.00m, "XYZ", ExternalReference: "ATM-1", Description: "cash"),
            "Currency");

        Assert.Contains("'XYZ'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("AmountRequest", message, StringComparison.Ordinal);
        Assert.DoesNotContain("ATM-1", message, StringComparison.Ordinal);   // no payload echo
    }

    [Fact]
    public void An_unknown_notification_channel_names_the_channel_not_the_whole_request()
    {
        var message = SingleErrorFor(
            new UpdatePreferencesRequestValidator(),
            new UpdatePreferencesRequest(
                EnabledChannels: ["Telegram"],
                SubscribedTypes: [],
                EmailAddress: "alice@bank.local"),
            "EnabledChannels");

        Assert.Contains("'Telegram'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdatePreferencesRequest", message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice@bank.local", message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_notification_type_names_the_type_not_the_whole_request()
    {
        var message = SingleErrorFor(
            new UpdatePreferencesRequestValidator(),
            new UpdatePreferencesRequest(
                EnabledChannels: ["Email"],
                SubscribedTypes: ["Nonsense"],
                PhoneNumber: "+37491123456"),
            "SubscribedTypes");

        Assert.Contains("'Nonsense'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdatePreferencesRequest", message, StringComparison.Ordinal);
        Assert.DoesNotContain("+37491123456", message, StringComparison.Ordinal);
    }

    [Fact]
    public void No_validator_message_in_the_system_echoes_its_request_object()
    {
        // Sweeps every rule, so a fourth instance of the bug cannot be added unnoticed.
        var cases = new (IValidator Validator, object Instance)[]
        {
            (new AmountRequestValidator(), new AmountRequest(-1m, "XYZ")),
            (new TransferRequestValidator(), new TransferRequest(Guid.Empty, Guid.Empty, -1m, "XYZ")),
            (new OpenAccountRequestValidator(), new OpenAccountRequest(Guid.Empty, "XYZ", -1m, -1m)),
            (new ChangeAccountStatusRequestValidator(), new ChangeAccountStatusRequest("Nope", "")),
            (new PlaceHoldRequestValidator(), new PlaceHoldRequest(-1m, "XYZ", "")),
            (new CaptureHoldRequestValidator(), new CaptureHoldRequest(-1m, "XYZ")),
            (new UpdatePreferencesRequestValidator(),
                new UpdatePreferencesRequest(["Telegram"], ["Nonsense"], "klingon", "Mars/Olympus_Mons",
                    LowBalanceThreshold: 5m, QuietHoursEnabled: true, QuietHoursStart: "nope")),
        };

        foreach (var (validator, instance) in cases)
        {
            var context = new ValidationContext<object>(instance);
            var result = validator.Validate(context);

            foreach (var failure in result.Errors)
            {
                Assert.DoesNotContain(
                    instance.GetType().Name, failure.ErrorMessage, StringComparison.Ordinal);
            }
        }
    }
}
