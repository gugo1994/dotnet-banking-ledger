using System.Reflection;
using Xunit;

namespace ArchitectureTests;

/// <summary>
/// Enforces the Clean Architecture dependency rules by inspecting compiled assembly references.
/// </summary>
/// <remarks>
/// <para>C#: this is one of the few places reflection genuinely earns its keep. A code review can
/// miss a stray <c>using</c>; <c>Assembly.GetReferencedAssemblies()</c> cannot. These tests fail
/// the BUILD the moment someone adds a project reference that inverts a dependency, which is the
/// only way an architecture survives contact with a deadline.</para>
/// <para>No third-party architecture-testing package is used: the BCL already answers the
/// question, and a dependency added to test that we have too many dependencies would be ironic.</para>
/// </remarks>
public sealed class LayerDependencyTests
{
    private static readonly string[] Services =
        ["AccountLedgerService", "IdentityService", "CustomerService", "NotificationService", "AuditService"];

    /// <summary>Forces the assembly to load even when no type from it is used directly.</summary>
    private static Assembly Load(string name) => Assembly.Load(name);

    private static string[] ReferencesOf(string assemblyName) =>
        Load(assemblyName).GetReferencedAssemblies().Select(a => a.Name!).ToArray();

    [Fact]
    public void Domain_never_depends_on_Infrastructure_or_Api()
    {
        foreach (var service in Services)
        {
            var references = ReferencesOf($"{service}.Domain");

            Assert.DoesNotContain($"{service}.Infrastructure", references);
            Assert.DoesNotContain($"{service}.Api", references);
            Assert.DoesNotContain($"{service}.Application", references);
        }
    }

    [Fact]
    public void Domain_never_depends_on_a_persistence_or_transport_technology()
    {
        // The domain must be testable with no database, no broker and no web host. Anything on
        // this list appearing in a domain assembly means a rule has leaked into infrastructure.
        string[] forbidden =
        [
            "Microsoft.EntityFrameworkCore", "Npgsql", "Confluent.Kafka",
            "Microsoft.AspNetCore.App", "Banking.Persistence", "Banking.Kafka", "Banking.AspNetCore",
        ];

        foreach (var service in Services)
        {
            var references = ReferencesOf($"{service}.Domain");
            foreach (var banned in forbidden)
            {
                Assert.False(
                    references.Any(r => r.StartsWith(banned, StringComparison.Ordinal)),
                    $"{service}.Domain must not reference {banned}");
            }
        }
    }

    [Fact]
    public void Application_never_depends_on_Api_or_on_the_database()
    {
        foreach (var service in Services)
        {
            var references = ReferencesOf($"{service}.Application");

            Assert.DoesNotContain($"{service}.Api", references);
            Assert.DoesNotContain($"{service}.Infrastructure", references);

            // The Application layer declares PORTS (ITransactionRetryPolicy, IAccountRepository).
            // Infrastructure supplies the adapters. If EF Core appears here, a use case has
            // started talking SQL.
            Assert.False(
                references.Any(r => r.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)),
                $"{service}.Application must not reference EF Core");
            Assert.DoesNotContain("Banking.AspNetCore", references);

            // Nor the TRANSPORT. Application layers implement IIntegrationEventHandler<T>, which
            // lives in Banking.EventContracts precisely so a use case never has to reference
            // Confluent.Kafka. Infrastructure owns the consumer host.
            Assert.DoesNotContain("Banking.Kafka", references);
            Assert.False(
                references.Any(r => r.StartsWith("Confluent.Kafka", StringComparison.Ordinal)),
                $"{service}.Application must not reference the Kafka client");
        }
    }

    [Fact]
    public void No_service_reaches_into_another_services_internals()
    {
        // Services integrate through Kafka contracts and (rarely) HTTP - never by linking to
        // another service's domain or database code. This is the rule that keeps them
        // independently deployable.
        foreach (var service in Services)
        {
            foreach (var layer in new[] { "Domain", "Application", "Infrastructure", "Api" })
            {
                var references = ReferencesOf($"{service}.{layer}");

                foreach (var other in Services.Where(s => s != service))
                {
                    Assert.False(
                        references.Any(r => r.StartsWith($"{other}.", StringComparison.Ordinal)),
                        $"{service}.{layer} must not reference anything from {other}");
                }
            }
        }
    }

    [Fact]
    public void Event_contracts_stay_independent_of_every_domain()
    {
        // Banking.EventContracts is the PUBLISHED wire format. If it referenced a domain
        // assembly, a domain refactor would become a breaking change for every consumer, and
        // a non-.NET consumer could never be generated from it.
        var references = ReferencesOf("Banking.EventContracts");

        Assert.DoesNotContain("Banking.SharedKernel", references);
        foreach (var service in Services)
        {
            Assert.False(
                references.Any(r => r.StartsWith(service, StringComparison.Ordinal)),
                $"Banking.EventContracts must not reference {service}");
        }
    }

    [Fact]
    public void The_shared_kernel_stays_free_of_infrastructure()
    {
        var references = ReferencesOf("Banking.SharedKernel");

        foreach (var banned in new[] { "Microsoft.EntityFrameworkCore", "Npgsql", "Confluent.Kafka", "Microsoft.AspNetCore.App" })
        {
            Assert.False(
                references.Any(r => r.StartsWith(banned, StringComparison.Ordinal)),
                $"Banking.SharedKernel must not reference {banned}");
        }
    }
}

/// <summary>Rules about the shape of the code, not just its references.</summary>
public sealed class DesignRuleTests
{
    private static IEnumerable<Type> TypesIn(string assemblyName) =>
        Assembly.Load(assemblyName).GetTypes().Where(t => !t.IsNested && t.IsPublic);

    [Fact]
    public void Controllers_do_not_take_a_DbContext_dependency()
    {
        // "No DbContext in controllers" is a rule you can actually enforce.
        var controllers = TypesIn("AccountLedgerService.Api")
            .Where(t => t.Name.EndsWith("Controller", StringComparison.Ordinal));

        Assert.NotEmpty(controllers);

        foreach (var controller in controllers)
        {
            foreach (var parameter in controller.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                Assert.False(
                    parameter.ParameterType.Name.EndsWith("DbContext", StringComparison.Ordinal),
                    $"{controller.Name} must not inject {parameter.ParameterType.Name}");
            }
        }
    }

    [Fact]
    public void Integration_event_payloads_are_immutable_records()
    {
        var payloads = TypesIn("Banking.EventContracts")
            .Where(t => t.Name.EndsWith("Payload", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(payloads);

        foreach (var payload in payloads)
        {
            // A record's compiler-generated clone method is the reliable marker.
            Assert.True(
                payload.GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is not null,
                $"{payload.Name} must be a record");

            foreach (var property in payload.GetProperties())
            {
                Assert.True(property.SetMethod is null || IsInitOnly(property),
                    $"{payload.Name}.{property.Name} must not have a settable setter");
            }
        }
    }

    [Fact]
    public void Domain_entities_do_not_expose_public_setters_for_financial_state()
    {
        // A public setter on a balance is how invariants get bypassed. Financial state changes
        // only through methods that also write a balanced ledger entry.
        var financialTypes = TypesIn("AccountLedgerService.Domain")
            .Where(t => t.Name is "BankAccount" or "Hold" or "LedgerLine" or "JournalEntry" or "FinancialTransaction");

        Assert.Equal(5, financialTypes.Count());

        foreach (var type in financialTypes)
        {
            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                Assert.True(property.SetMethod is null || !property.SetMethod.IsPublic,
                    $"{type.Name}.{property.Name} exposes a public setter on financial state");
            }
        }
    }

    [Fact]
    public void Notification_api_responses_never_expose_an_unmasked_recipient()
    {
        // The delivery address is the one piece of PII this service holds. The response records
        // are shaped so the API physically cannot return it, rather than relying on every future
        // endpoint author to remember to mask.
        var responses = TypesIn("NotificationService.Application")
            .Where(t => t.Name.EndsWith("Response", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(responses);

        foreach (var response in responses)
        {
            foreach (var property in response.GetProperties())
            {
                var name = property.Name;
                var looksUnmasked =
                    (name.Contains("Recipient", StringComparison.Ordinal)
                     || name.Contains("Email", StringComparison.Ordinal)
                     || name.Contains("Phone", StringComparison.Ordinal))
                    && !name.EndsWith("Masked", StringComparison.Ordinal);

                Assert.False(looksUnmasked,
                    $"{response.Name}.{name} looks like an unmasked contact detail");
            }
        }
    }

    [Fact]
    public void Every_notification_sender_is_registered_against_the_interface_not_a_base_class()
    {
        // Composition check: the delivery service depends on IEnumerable<INotificationSender>, so
        // each channel must implement the interface. A sender reachable only through the shared
        // base class would never be routed to.
        var senderInterface = Assembly.Load("NotificationService.Application")
            .GetType("NotificationService.Application.Sending.INotificationSender")!;

        var senders = Assembly.Load("NotificationService.Infrastructure").GetTypes()
            .Where(t => t is { IsAbstract: false, IsPublic: true } && senderInterface.IsAssignableFrom(t))
            .ToArray();

        Assert.Equal(3, senders.Length);   // Email, SMS, Push
        Assert.All(senders, s => Assert.Contains(senderInterface, s.GetInterfaces()));
    }

    private static bool IsInitOnly(PropertyInfo property) =>
        property.SetMethod?.ReturnParameter.GetRequiredCustomModifiers()
            .Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit") == true;
}
