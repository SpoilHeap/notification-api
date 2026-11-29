using System.Reflection;
using NetArchTest.Rules;
using NotificationApi.Application.ApiAccess;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Channels;
using NotificationApi.Application.Common;
using NotificationApi.Application.Discovery;
using NotificationApi.Application.Events;
using NotificationApi.Application.Instances;
using NotificationApi.Application.Notifications;
using NotificationApi.Application.Recipients;
using NotificationApi.Application.Settings;

namespace NotificationApi.ArchitectureTests;

/// <summary>Enforces the dependency rule (engineering_standards.md §2.1, §4.5).</summary>
public sealed class LayeringTests
{
    private const string Domain = "NotificationApi.Domain";
    private const string Application = "NotificationApi.Application";
    private const string Infrastructure = "NotificationApi.Infrastructure";
    private const string Web = "NotificationApi.Web";

    private static readonly Assembly DomainAssembly = typeof(global::NotificationApi.Domain.Recipients.Handle).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(INotificationChannel).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(global::NotificationApi.Infrastructure.StorageOptions).Assembly;
    private static readonly Assembly WebAssembly = typeof(Program).Assembly;

    [Fact]
    public void Domain_depends_on_nothing_else() =>
        Types.InAssembly(DomainAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(Application, Infrastructure, Web, "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "System.Net.Http")
            .GetResult()
            .ShouldPass();

    [Fact]
    public void Application_does_not_depend_on_infrastructure_web_or_ef() =>
        Types.InAssembly(ApplicationAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(Infrastructure, Web, "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore")
            .GetResult()
            .ShouldPass();

    [Fact]
    public void Infrastructure_does_not_depend_on_web() =>
        Types.InAssembly(InfrastructureAssembly)
            .ShouldNot()
            .HaveDependencyOn(Web)
            .GetResult()
            .ShouldPass();

    [Fact]
    public void Web_uses_infrastructure_only_from_the_composition_root() =>
        Types.InAssembly(WebAssembly)
            .That()
            .DoNotHaveName("Program")
            .And()
            .DoNotHaveNameStartingWith("<") // compiler-generated
            .ShouldNot()
            .HaveDependencyOn(Infrastructure)
            .GetResult()
            .ShouldPass();

    public static TheoryData<Type> Ports =>
    [
        typeof(INotificationChannel),
        typeof(IDiscoveryPublisher),
        typeof(ISecretProtector),
        typeof(ITimeLimitedProtector),
        typeof(IApiClientRepository),
        typeof(IUnitOfWork),
        typeof(IInstanceRepository),
        typeof(IHaEventPublisher),
        typeof(IPendingHaEvents),
        typeof(IContactRepository),
        typeof(IGroupRepository),
        typeof(IAuditLogRepository),
        typeof(INotificationRepository),
        typeof(ISettingsRepository),
    ];

    [Theory]
    [MemberData(nameof(Ports))]
    public void Port_implementations_live_in_infrastructure_and_are_sealed(Type port) =>
        Types.InAssemblies([ApplicationAssembly, InfrastructureAssembly, WebAssembly])
            .That()
            .ImplementInterface(port)
            .Should()
            .ResideInNamespaceStartingWith(Infrastructure)
            .And()
            .BeSealed()
            .GetResult()
            .ShouldPass();

    [Fact]
    public void Domain_and_application_types_are_sealed_unless_abstract_or_static() =>
        Types.InAssemblies([DomainAssembly, ApplicationAssembly])
            .That()
            .AreClasses()
            .And()
            .AreNotAbstract() // static classes are abstract and sealed in IL
            .And()
            .DoNotHaveNameStartingWith("<")
            .Should()
            .BeSealed()
            .GetResult()
            .ShouldPass();

    [Fact]
    public void Plaintext_api_tokens_are_never_persisted_by_infrastructure() =>
        // The token is stored only as a hash and in protected form (ADR 0012): no EF configuration or
        // repository should handle the plaintext type.
        Types.InAssembly(InfrastructureAssembly)
            .That()
            .ResideInNamespaceStartingWith($"{Infrastructure}.Persistence")
            .ShouldNot()
            .HaveDependencyOn(typeof(global::NotificationApi.Domain.ApiClients.ApiToken).FullName!)
            .GetResult()
            .ShouldPass();

    [Fact]
    public void Web_pages_do_not_touch_repositories_directly() =>
        // Pages call use cases; persistence ports are for the Application layer only.
        Types.InAssembly(WebAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                typeof(IContactRepository).FullName!,
                typeof(IGroupRepository).FullName!,
                typeof(IAuditLogRepository).FullName!,
                typeof(INotificationRepository).FullName!,
                typeof(ISettingsRepository).FullName!)
            .GetResult()
            .ShouldPass();
}

public sealed class ChannelTests
{
    [Fact]
    public void Channels_send_rendered_text_and_never_format_messages_themselves() =>
        // Formatting is one place (MessageFormatter, AC24/AC25); channels send OutboundMessage.Text.
        Types.InAssembly(typeof(global::NotificationApi.Infrastructure.StorageOptions).Assembly)
            .That()
            .ImplementInterface(typeof(INotificationChannel))
            .ShouldNot()
            .HaveDependencyOn(typeof(global::NotificationApi.Domain.Notifications.MessageFormatter).FullName!)
            .GetResult()
            .ShouldPass();
}

internal static class TestResultExtensions
{
    public static void ShouldPass(this NetArchTest.Rules.TestResult result) =>
        result.IsSuccessful.ShouldBeTrue(
            "Violating types: " + string.Join(", ", result.FailingTypeNames ?? []));
}
