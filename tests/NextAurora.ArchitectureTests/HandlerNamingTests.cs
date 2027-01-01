using System.Reflection;
using AwesomeAssertions;
using Xunit;

namespace NextAurora.ArchitectureTests;

/// <summary>
/// Wolverine only finds message handlers in classes whose name ends in <c>Handler</c> or
/// <c>Consumer</c>. It skips any other class without an error and drops the messages meant for it.
/// This test fails the build instead.
/// </summary>
public class HandlerNamingTests
{
    private static readonly string[] HandlerMethods = ["Handle", "HandleAsync"];

    [Theory]
    [InlineData(typeof(CatalogService.Domain.Product))]
    [InlineData(typeof(OrderService.Domain.Order))]
    [InlineData(typeof(PaymentService.Domain.Payment))]
    [InlineData(typeof(ShippingService.Domain.Shipment))]
    [InlineData(typeof(NotificationService.Features.SendNotificationHandler))]
    public void Message_handlers_have_a_name_Wolverine_finds(Type anyTypeInService)
    {
        // ARRANGE — any type of the service gives us its compiled assembly.
        var assembly = anyTypeInService.Assembly;

        // ACT — collect every class that declares a public Handle or HandleAsync method.
        var handlers = assembly.GetTypes()
            .Where(type => type.IsClass && type
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Any(method => HandlerMethods.Contains(method.Name, StringComparer.Ordinal)))
            .Select(type => type.Name)
            .ToList();

        // ASSERT — two things:
        //  1) Something was found. Without this check, a scan that looks in the wrong place would
        //     find nothing and pass.
        //  2) Every name has an ending that Wolverine looks for.
        handlers.Should().NotBeEmpty(because: "every service handles messages, so an empty list means this test looks in the wrong place");
        handlers.Should().OnlyContain(
            name => name.EndsWith("Handler", StringComparison.Ordinal) || name.EndsWith("Consumer", StringComparison.Ordinal),
            because: "Wolverine skips handler classes with any other name");
    }
}
