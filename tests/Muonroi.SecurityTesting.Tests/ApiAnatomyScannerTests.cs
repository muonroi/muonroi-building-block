using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Tests.Fixtures;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.SecurityTesting.Tests;

public sealed class ApiAnatomyScannerTests
{
    [Fact]
    public void Scan_Extracts_All_Five_Layers_Accurately_From_Live_Host()
    {
        using MuonroiSecurityWebAppFactory<TestSecurityAppStartup> factory = new();
        IApiAnatomyScanner scanner = factory.Services.GetRequiredService<IApiAnatomyScanner>();

        MApiSecurityGraph graph = scanner.Scan(factory.Services);

        graph.Endpoints.Should().NotBeEmpty();

        // Layer 1 & 2: Public endpoint with [MPublicEndpoint]
        MApiSecurityEndpointNode healthNode = graph.Endpoints
            .Single(e => e.EndpointId == "GET /api/health");
        healthNode.EndpointAuth.HasPublicEndpointAttribute.Should().BeTrue();
        healthNode.EndpointAuth.PublicEndpointReason.Should().Be("Health probe");
        healthNode.EndpointAuth.RequiresTenantIsolation.Should().BeFalse();

        // Layer 2: Generic PermissionAttribute<TestPermission> (bitmask) & AuthorizePermissionAttribute & MOwnerScoped
        MApiSecurityEndpointNode bitmaskNode = graph.Endpoints
            .Single(e => e.EndpointId == "POST /api/protected-orders/bitmask");
        bitmaskNode.EndpointAuth.Permissions.Should().ContainSingle(p =>
            p.PermissionName == nameof(TestPermission.OrdersWrite)
            && p.BitmaskValue == (long)TestPermission.OrdersWrite
            && p.SourceAttribute == "PermissionAttribute");

        MApiSecurityEndpointNode stringPermNode = graph.Endpoints
            .Single(e => e.EndpointId == "POST /api/protected-orders/string-perm");
        stringPermNode.EndpointAuth.Permissions.Should().ContainSingle(p =>
            p.PermissionName == "Orders.Approve"
            && p.SourceAttribute == "AuthorizePermissionAttribute");

        MApiSecurityEndpointNode ownerScopedNode = graph.Endpoints
            .Single(e => e.EndpointId == "GET /api/protected-orders/{orderId:guid}");
        ownerScopedNode.EndpointAuth.IsOwnerScoped.Should().BeTrue();
        ownerScopedNode.EndpointAuth.OwnerPropertyName.Should().Be("CreatorUserId");
        ownerScopedNode.EndpointAuth.OwnerRouteParameterName.Should().Be("orderId");

        // Layer 3: Mediator [MAuthorize] + IMTenantRequest
        MApiSecurityEndpointNode mediatorNode = graph.Endpoints
            .Single(e => e.EndpointId == "POST /api/audit/export");
        mediatorNode.Mediator.Should().NotBeNull();
        mediatorNode.Mediator!.HasMAuthorize.Should().BeTrue();
        mediatorNode.Mediator.Roles.Should().Contain("Auditor");
        mediatorNode.Mediator.Permissions.Should().Contain("Audit.Export");
        mediatorNode.Mediator.ImplementsTenantRequest.Should().BeTrue();

        // Layer 1: Direct MEntity binding & unwrapped MResponse<OrderEntity> sensitive exposure
        MApiSecurityEndpointNode directBindNode = graph.Endpoints
            .Single(e => e.EndpointId == "POST /api/direct-orders");
        directBindNode.Transport.BindsEntityDirectly.Should().BeTrue();

        MApiSecurityEndpointNode directExposeNode = graph.Endpoints
            .Single(e => e.EndpointId == "GET /api/direct-orders/{id:guid}");
        directExposeNode.Transport.ExposesSensitiveEntityDirectly.Should().BeTrue();
        directExposeNode.ValidationAndStorage.SensitivePropertyNames
            .Should().Contain(nameof(OrderEntity.PaymentCardSecret));

        // Layer 4: FluentValidation + DataAnnotations + EF Core SQLite column correlation
        MApiSecurityEndpointNode createOrderNode = graph.Endpoints
            .Single(e => e.EndpointId == "POST /api/orders");
        createOrderNode.ValidationAndStorage.ValidatorTypeName.Should().Be(typeof(CreateOrderDtoValidator).FullName);
        createOrderNode.ValidationAndStorage.MappedEntityTypeName.Should().Be(typeof(OrderEntity).FullName);
        createOrderNode.ValidationAndStorage.EntityIsTenantScoped.Should().BeTrue();

        MFieldConstraintDescriptor customerCodeField = createOrderNode.ValidationAndStorage.FieldConstraints
            .Single(f => f.FieldPath == nameof(CreateOrderDto.CustomerCode));
        customerCodeField.IsNotEmpty.Should().BeTrue();
        customerCodeField.MinLength.Should().Be(3);
        customerCodeField.MaxLength.Should().Be(500);

        MFieldConstraintDescriptor amountField = createOrderNode.ValidationAndStorage.FieldConstraints
            .Single(f => f.FieldPath == nameof(CreateOrderDto.Amount));
        amountField.GreaterThan.Should().Be(0m);
        amountField.LessThan.Should().Be(10000m);

        MFieldConstraintDescriptor emailField = createOrderNode.ValidationAndStorage.FieldConstraints
            .Single(f => f.FieldPath == nameof(CreateOrderDto.ContactEmail));
        emailField.IsEmail.Should().BeTrue();

        MDbColumnConstraintDescriptor customerCodeCol = createOrderNode.ValidationAndStorage.DbColumnConstraints
            .Single(c => c.PropertyName == nameof(OrderEntity.CustomerCode));
        customerCodeCol.MaxLength.Should().Be(50);
        customerCodeCol.IsNullable.Should().BeFalse();

        // Layer 5: RuleFlow workflow + FEEL boundary extraction + external sinks
        createOrderNode.RuleEngineAndSinks.Should().NotBeNull();
        createOrderNode.RuleEngineAndSinks!.WorkflowNames.Should().Contain("OrderApprovalFlow");
        createOrderNode.RuleEngineAndSinks.FeelExpressions.Should().Contain("input.amount >= 500");
        createOrderNode.RuleEngineAndSinks.NumericThresholds.Should().Contain(500m);
        createOrderNode.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "Http");
        createOrderNode.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "Sql");
    }

    [Fact]
    public void Scan_Detects_Insecure_Runtime_Posture_In_Production()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.Configuration["Swagger:ExposeInProduction"] = "true";
        builder.Configuration["Diagnostics:AllowDeepTraceHeaderInNonDevelopment"] = "true";
        builder.Services.Configure<MultiTenantOptions>(o => o.RequireTenantClaimForAuthenticatedUser = false);

        using WebApplication app = builder.Build();
        app.MapGet("/swagger/v1/swagger.json", () => "{}");

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(app.Services);

        graph.Posture.EnvironmentName.Should().Be(Environments.Production);
        graph.Posture.SwaggerExposedPublicly.Should().BeTrue();
        graph.Posture.DeepTraceHeaderAllowedInNonDevelopment.Should().BeTrue();
        graph.Posture.RequireTenantClaimForAuthenticatedUser.Should().BeFalse();
    }
}
