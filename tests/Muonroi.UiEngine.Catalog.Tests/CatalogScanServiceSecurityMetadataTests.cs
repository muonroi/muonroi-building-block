using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.AspNetCore.Attributes;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging.Abstractions;
using Muonroi.UiEngine.Catalog.Models;
using Muonroi.UiEngine.Catalog.Services;
using NSubstitute;

namespace Muonroi.UiEngine.Catalog.Tests;

public sealed class CatalogScanServiceSecurityMetadataTests
{
    public enum OrderPermission
    {
        View = 1,
        Approve = 2,
        Delete = 4
    }

    [Authorize(Roles = "Admin, Auditor", Policy = "RequireMfa", AuthenticationSchemes = "Bearer")]
    private sealed class SampleOrdersController : ControllerBase
    {
        [HttpPost("api/v1/orders/{orderId}/approve")]
        [Permission<OrderPermission>(OrderPermission.Approve)]
        [AuthorizePermission("orders.approve")]
        [MOwnerScoped(OwnerPropertyName = "CreatorUserId", RouteParameterName = "orderId")]
        public IActionResult Approve(Guid orderId) => Ok(orderId);

        [HttpPost("api/v1/webhooks/stripe")]
        [MPublicEndpoint("Webhook signature verified via HMAC")]
        public IActionResult StripeWebhook() => Ok();
    }

    [GenericCrudPermission(PermissionPrefix = "Invoices", CreatePermission = "Invoices.Issue")]
    private sealed class SampleInvoicesController : ControllerBase
    {
        [HttpGet("api/v1/invoices")]
        public IActionResult List() => Ok();

        [HttpPost("api/v1/invoices")]
        public IActionResult Create() => Ok();
    }

    private sealed class DerivedOrderPermissionAttribute(OrderPermission requiredPermission)
        : PermissionAttribute<OrderPermission>(requiredPermission);

    private abstract class GenericCrudBaseController<TEntity> : ControllerBase
        where TEntity : class;

    private sealed class CustomerContractEntity;

    [GenericCrudPermission]
    private sealed class CustomerContractsController : GenericCrudBaseController<CustomerContractEntity>
    {
        [HttpDelete("api/v1/contracts/{id}")]
        [DerivedOrderPermission(OrderPermission.Delete)]
        public IActionResult Remove(Guid id) => Ok(id);
    }

    [GenericCrudPermission(SkipPermissionCheck = true)]
    [MPublicEndpoint("Controller default public")]
    private sealed class SkippedCrudController : ControllerBase
    {
        [HttpGet("api/v1/public-status")]
        [MPublicEndpoint("Action-specific public health probe")]
        public IActionResult Status() => Ok();
    }

    [Fact]
    public async Task ScanApisAsync_ExtractsRolesPermissionsPublicEndpointAndOwnerScopedMetadata()
    {
        ApiDescription approveApi = CreateApiDescription(
            typeof(SampleOrdersController),
            nameof(SampleOrdersController.Approve),
            "POST",
            "api/v1/orders/{orderId}/approve");

        ApiDescription webhookApi = CreateApiDescription(
            typeof(SampleOrdersController),
            nameof(SampleOrdersController.StripeWebhook),
            "POST",
            "api/v1/webhooks/stripe");

        ApiDescription listInvoicesApi = CreateApiDescription(
            typeof(SampleInvoicesController),
            nameof(SampleInvoicesController.List),
            "GET",
            "api/v1/invoices");

        ApiDescription createInvoiceApi = CreateApiDescription(
            typeof(SampleInvoicesController),
            nameof(SampleInvoicesController.Create),
            "POST",
            "api/v1/invoices");

        CatalogScanService sut = CreateSut(approveApi, webhookApi, listInvoicesApi, createInvoiceApi);

        IReadOnlyList<MUiEngineCatalogApiDescriptor> descriptors = await sut.ScanApisAsync();

        MUiEngineCatalogApiDescriptor approve = descriptors.Single(
            x => x.Route == "/api/v1/orders/{orderId}/approve" && x.HttpMethod == "POST");
        approve.Roles.Should().Equal("Admin", "Auditor");
        approve.Policies.Should().Equal("RequireMfa");
        approve.AuthSchemes.Should().Equal("Bearer");
        approve.Permissions.Should().Equal("Approve", "orders.approve");
        approve.IsOwnerScoped.Should().BeTrue();
        approve.IsPublicEndpoint.Should().BeFalse();
        approve.PublicEndpointReason.Should().BeNull();
        approve.RequiresTenantId.Should().BeTrue();

        MUiEngineCatalogApiDescriptor webhook = descriptors.Single(
            x => x.Route == "/api/v1/webhooks/stripe" && x.HttpMethod == "POST");
        webhook.IsPublicEndpoint.Should().BeTrue();
        webhook.PublicEndpointReason.Should().Be("Webhook signature verified via HMAC");
        webhook.IsOwnerScoped.Should().BeFalse();
        webhook.RequiresTenantId.Should().BeFalse();

        MUiEngineCatalogApiDescriptor listInvoices = descriptors.Single(
            x => x.Route == "/api/v1/invoices" && x.HttpMethod == "GET");
        listInvoices.Permissions.Should().Equal("Invoices.View");
        listInvoices.RequiresTenantId.Should().BeTrue();

        MUiEngineCatalogApiDescriptor createInvoice = descriptors.Single(
            x => x.Route == "/api/v1/invoices" && x.HttpMethod == "POST");
        createInvoice.Permissions.Should().Equal("Invoices.Issue");
        createInvoice.RequiresTenantId.Should().BeTrue();
    }

    [Fact]
    public async Task BuildGraphAsync_EnrichesEndpointNodesWithSecurityMetadata()
    {
        ApiDescription approveApi = CreateApiDescription(
            typeof(SampleOrdersController),
            nameof(SampleOrdersController.Approve),
            "POST",
            "api/v1/orders/{orderId}/approve");

        ApiDescription webhookApi = CreateApiDescription(
            typeof(SampleOrdersController),
            nameof(SampleOrdersController.StripeWebhook),
            "POST",
            "api/v1/webhooks/stripe");

        CatalogScanService sut = CreateSut(approveApi, webhookApi);

        MUiEngineCatalogGraph graph = await sut.BuildGraphAsync();

        MUiEngineCatalogGraphNode approveNode = graph.Nodes.Single(
            x => x.Id == "endpoint:POST:/api/v1/orders/{orderid}/approve");
        approveNode.Data["permissions"].Should().Be("Approve,orders.approve");
        approveNode.Data["roles"].Should().Be("Admin,Auditor");
        approveNode.Data["isOwnerScoped"].Should().Be("true");
        approveNode.Data["isPublicEndpoint"].Should().Be("false");
        approveNode.Data["publicEndpointReason"].Should().BeNull();

        MUiEngineCatalogGraphNode webhookNode = graph.Nodes.Single(
            x => x.Id == "endpoint:POST:/api/v1/webhooks/stripe");
        webhookNode.Data["isPublicEndpoint"].Should().Be("true");
        webhookNode.Data["publicEndpointReason"].Should().Be("Webhook signature verified via HMAC");
        webhookNode.Data["isOwnerScoped"].Should().Be("false");
    }

    [Fact]
    public async Task ScanApisAsync_SupportsDerivedPermissionAttributeEntityFallbackAndEmptyEndpointMetadata()
    {
        ApiDescription removeContractApi = CreateApiDescription(
            typeof(CustomerContractsController),
            nameof(CustomerContractsController.Remove),
            "DELETE",
            "api/v1/contracts/{id}",
            populateEndpointMetadata: false);

        ApiDescription publicStatusApi = CreateApiDescription(
            typeof(SkippedCrudController),
            nameof(SkippedCrudController.Status),
            "GET",
            "api/v1/public-status",
            populateEndpointMetadata: false);

        CatalogScanService sut = CreateSut(removeContractApi, publicStatusApi);

        IReadOnlyList<MUiEngineCatalogApiDescriptor> descriptors = await sut.ScanApisAsync();

        MUiEngineCatalogApiDescriptor removeContract = descriptors.Single(
            x => x.Route == "/api/v1/contracts/{id}" && x.HttpMethod == "DELETE");
        removeContract.Permissions.Should().Equal("CustomerContract.Delete", "Delete");
        removeContract.RequiresTenantId.Should().BeTrue();

        MUiEngineCatalogApiDescriptor publicStatus = descriptors.Single(
            x => x.Route == "/api/v1/public-status" && x.HttpMethod == "GET");
        publicStatus.Permissions.Should().BeEmpty();
        publicStatus.IsPublicEndpoint.Should().BeTrue();
        publicStatus.PublicEndpointReason.Should().Be("Action-specific public health probe");
        publicStatus.RequiresTenantId.Should().BeFalse();
    }

    private static CatalogScanService CreateSut(params ApiDescription[] apis)
    {
        IApiDescriptionGroupCollectionProvider provider = Substitute.For<IApiDescriptionGroupCollectionProvider>();
        ApiDescriptionGroup group = new("v1", apis);
        provider.ApiDescriptionGroups.Returns(new ApiDescriptionGroupCollection([group], version: 1));

        IServiceProvider services = new ServiceCollection().BuildServiceProvider();
        IMLog<CatalogScanService> logger = Substitute.For<IMLog<CatalogScanService>>();

        return new CatalogScanService(provider, services, logger);
    }

    private static ApiDescription CreateApiDescription(
        Type controllerType,
        string methodName,
        string httpMethod,
        string relativePath,
        bool populateEndpointMetadata = true)
    {
        MethodInfo methodInfo = controllerType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Method '{methodName}' not found on '{controllerType.Name}'.");

        List<object> endpointMetadata = populateEndpointMetadata
            ?
            [
                .. controllerType.GetCustomAttributes(inherit: true),
                .. methodInfo.GetCustomAttributes(inherit: true)
            ]
            : [];

        string controllerShortName = controllerType.Name.EndsWith("Controller", StringComparison.Ordinal)
            ? controllerType.Name[..^"Controller".Length]
            : controllerType.Name;

        ControllerActionDescriptor actionDescriptor = new()
        {
            ControllerName = controllerShortName,
            ActionName = methodName,
            ControllerTypeInfo = controllerType.GetTypeInfo(),
            MethodInfo = methodInfo,
            EndpointMetadata = endpointMetadata,
            RouteValues = new Dictionary<string, string?>
            {
                ["controller"] = controllerShortName,
                ["action"] = methodName
            }
        };

        return new ApiDescription
        {
            HttpMethod = httpMethod,
            RelativePath = relativePath,
            ActionDescriptor = actionDescriptor
        };
    }
}
