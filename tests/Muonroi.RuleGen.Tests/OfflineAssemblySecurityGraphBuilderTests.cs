using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Muonroi.Core.Abstractions.SecurityTesting;

namespace Muonroi.RuleGen.Tests;

[Collection(BuildSerialCollection.Name)]
public sealed class OfflineAssemblySecurityGraphBuilderTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muonroi-rulegen-offline-graph-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[OfflineAssemblySecurityGraphBuilderTests] Cleanup warning for '{dir}': {ex.Message}");
        }
    }

    private static string CompileAssembly(
        string outputDir,
        string assemblyName,
        string source,
        params string[] extraReferencePaths)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)
            ?? AppContext.BaseDirectory;

        List<MetadataReference> references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(typeof(MPublicEndpointAttribute).Assembly.Location)
        ];

        foreach (string extra in extraReferencePaths)
        {
            references.Add(MetadataReference.CreateFromFile(extra));
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        string dllPath = Path.Combine(outputDir, $"{assemblyName}.dll");
        EmitResult emitResult = compilation.Emit(dllPath);
        if (!emitResult.Success)
        {
            string diagnostics = string.Join(Environment.NewLine, emitResult.Diagnostics.Select(static d => d.ToString()));
            throw new InvalidOperationException($"Failed to compile test assembly '{assemblyName}':\n{diagnostics}");
        }

        return dllPath;
    }

    [Fact]
    public void BuildFromAssembly_WhenPathEmptyOrMissing_ShouldThrow()
    {
        Action emptyAct = () => OfflineAssemblySecurityGraphBuilder.BuildFromAssembly("   ");
        emptyAct.Should().Throw<MArgumentException>();

        string missing = Path.Combine(Path.GetTempPath(), "muonroi-rulegen-missing", $"{Guid.NewGuid():N}.dll");
        Action missingAct = () => OfflineAssemblySecurityGraphBuilder.BuildFromAssembly(missing);
        missingAct.Should().Throw<Exception>()
            .WithMessage("*does not exist*");
    }

    [Fact]
    public void BuildFromAssembly_ComprehensiveApiAssembly_ShouldExtractAllFiveSecurityLayers()
    {
        string tempDir = CreateTempDir();
        try
        {
            // Compile a sibling assembly first so OfflineInspectionLoadContext.Load exercises sibling resolution
            string siblingDll = CompileAssembly(tempDir, "SiblingContracts", """
                namespace SiblingContracts;

                public interface ISiblingMarker { }
                public class SiblingBaseEntity { public long Id { get; set; } }
                """);

            string mainDll = CompileAssembly(tempDir, "RichOfflineApi", """
                using System;
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Muonroi.Core.Abstractions.SecurityTesting;
                using SiblingContracts;

                namespace RichOfflineApi;

                // ---- Mock ASP.NET / Muonroi attributes & base types ----
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class ApiControllerAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Class)]
                public sealed class ControllerAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Class)]
                public sealed class NonControllerAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class NonActionAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
                public sealed class RouteAttribute(string template) : Attribute
                {
                    public string Template { get; } = template;
                }

                public abstract class HttpMethodAttribute(IEnumerable<string> methods, string? template = null) : Attribute
                {
                    public IEnumerable<string> HttpMethods { get; } = methods;
                    public string? Template { get; } = template;
                }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class CustomVerbAttribute(string? template = null) : HttpMethodAttribute(new[] { "OPTIONS", "HEAD" }, template) { }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpGetAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpPostAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpPutAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpDeleteAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpPatchAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpHeadAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpOptionsAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

                public interface IAllowAnonymous { }
                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
                public sealed class AllowAnonymousAttribute : Attribute, IAllowAnonymous { }

                public interface IAuthorizeData { string? Roles { get; set; } string? Policy { get; set; } }
                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                public sealed class AuthorizeAttribute : Attribute, IAuthorizeData
                {
                    public string? Roles { get; set; }
                    public string? Policy { get; set; }
                }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                public sealed class CustomAuthDataAttribute : Attribute, IAuthorizeData
                {
                    public string? Roles { get; set; } = "Auditor";
                    public string? Policy { get; set; } = "AuditPolicy";
                }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                public sealed class AuthorizePermissionAttribute(string key) : Attribute
                {
                    public string PermissionKey { get; } = key;
                }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
                public sealed class GenericCrudPermissionAttribute : Attribute
                {
                    public bool SkipPermissionCheck { get; set; }
                    public string? PermissionPrefix { get; set; }
                    public string? ReadPermission { get; set; }
                    public string? CreatePermission { get; set; }
                    public string? UpdatePermission { get; set; }
                    public string? DeletePermission { get; set; }
                }

                public abstract class PermissionAttribute<TEnum>(TEnum perm) : Attribute where TEnum : Enum
                {
                    public TEnum RequiredPermission { get; } = perm;
                }

                [Flags]
                public enum SamplePermissions : long { Read = 1, Write = 2 }

                [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
                public sealed class SamplePermissionAttribute(SamplePermissions perm) : PermissionAttribute<SamplePermissions>(perm) { }

                // Shadow attributes matching by name (for cross-ALC name-based fallback branches)
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class LocalPublicAttr : Attribute { }

                [AttributeUsage(AttributeTargets.Parameter)]
                public sealed class FromBodyAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Parameter)]
                public sealed class FromRouteAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Parameter)]
                public sealed class FromQueryAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Parameter)]
                public sealed class FromHeaderAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Parameter)]
                public sealed class FromServicesAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
                public sealed class MTraceSensitiveAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Property)]
                public sealed class RequiredAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Property)]
                public sealed class MinLengthAttribute(int length) : Attribute { public int Length { get; } = length; }
                [AttributeUsage(AttributeTargets.Property)]
                public sealed class MaxLengthAttribute(int length) : Attribute { public int Length { get; } = length; }
                [AttributeUsage(AttributeTargets.Property)]
                public sealed class StringLengthAttribute(int max) : Attribute
                {
                    public int MaximumLength { get; } = max;
                    public int MinimumLength { get; set; }
                }
                [AttributeUsage(AttributeTargets.Property)]
                public sealed class RangeAttribute(double min, double max) : Attribute
                {
                    public object Minimum { get; } = min;
                    public object Maximum { get; } = max;
                }
                [AttributeUsage(AttributeTargets.Property)]
                public sealed class RegularExpressionAttribute(string pattern) : Attribute { public string Pattern { get; } = pattern; }
                [AttributeUsage(AttributeTargets.Property)]
                public sealed class EmailAddressAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                public sealed class BindRuleContextAttribute(string wf) : Attribute { public string WorkflowName { get; } = wf; }

                [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
                public sealed class MAuthorizeAttribute : Attribute
                {
                    public string? Roles { get; set; }
                    public string? Permissions { get; set; }
                    public string? Policy { get; set; }
                }

                public interface IRequest<TResponse> { }
                public interface IMTenantRequest { }

                public sealed class HttpContext { }
                public sealed class ClaimsPrincipal { }
                public interface IActionResult { }
                public class ActionResult { }
                public class ActionResult<T> { }
                public class MResponse<T> { }
                public interface IResult { }

                public abstract class ControllerBase { }
                public abstract class GenericCrudBase<TEntity> : ControllerBase where TEntity : class { }

                public abstract class MEntity : SiblingBaseEntity { }

                public sealed class ProductEntity : MEntity
                {
                    public string Name { get; set; } = "";
                    [MTraceSensitive]
                    public string SecretCost { get; set; } = "";
                }

                [MAuthorize(Roles = "OrderAdmin,Manager", Permissions = "Orders.Create, Orders.View", Policy = "OrderPolicy")]
                public sealed class CreateOrderCommand : IRequest<string>, IMTenantRequest, ISiblingMarker
                {
                    [Required]
                    [StringLength(120, MinimumLength = 3)]
                    public string Title { get; set; } = "";

                    [MinLength(2)]
                    [MaxLength(64)]
                    [RegularExpression("^[A-Z0-9]+$")]
                    public string Code { get; set; } = "";

                    [Range(1.0, 9999.0)]
                    public decimal Amount { get; set; }

                    [EmailAddress]
                    [MTraceSensitive]
                    public string CustomerEmail { get; set; } = "";

                    public string WriteOnlyProp { set { _ = value; } }
                }

                [MAuthorize(Roles = "Reader")]
                public sealed class SearchOrdersQuery : IRequest<string> { }

                // ---- Non-controllers & ignored types ----
                public abstract class AbstractController : ControllerBase { }
                internal class InternalController : ControllerBase { }
                public class GenericController<T> : ControllerBase { }
                [NonController]
                public class IgnoredNonController : ControllerBase
                {
                    [HttpGet("nope")]
                    public string Nope() => "";
                }
                public class PlainHelperClass { }

                // ---- Controller 1: Rich features ----
                [ApiController]
                [Route("api/[controller]")]
                [Authorize(Roles = "User, Admin", Policy = "BasePolicy")]
                [BindRuleContext("order-workflow")]
                [BindRuleContext("order-workflow")]
                public sealed class OrdersController : ControllerBase, IDisposable
                {
                    public string IgnoredProperty { get; set; } = "";

                    public void Dispose() { }

                    [NonAction]
                    public string NotAnAction() => "";

                    [HttpPost("create")]
                    [AuthorizePermission("Orders.Create")]
                    [AuthorizePermission("Orders.Create")]
                    [SamplePermission(SamplePermissions.Write)]
                    [MOwnerScoped(OwnerPropertyName = "CreatorId", RouteParameterName = "id")]
                    [BindRuleContext("risk-workflow")]
                    public Task<ActionResult<MResponse<List<ProductEntity>>>> CreateAsync(
                        [FromBody] CreateOrderCommand cmd,
                        [FromHeader] string? traceId,
                        [FromQuery] int pageIndex = 1,
                        [FromServices] object? injected = null,
                        CancellationToken ct = default,
                        HttpContext? http = null,
                        ClaimsPrincipal? principal = null)
                    {
                        return Task.FromResult(new ActionResult<MResponse<List<ProductEntity>>>());
                    }

                    [HttpGet("/absolute//path/{id:guid}/{*slug}")]
                    [MPublicEndpoint("Public detail")]
                    [AllowAnonymous]
                    public ValueTask<ProductEntity[]> GetAbsolute(
                        Guid id,
                        [FromRoute] string slug,
                        [MTraceSensitive] string apiKey,
                        int? pageSize = null)
                    {
                        return ValueTask.FromResult(Array.Empty<ProductEntity>());
                    }

                    [HttpPut("{id}")]
                    [CustomAuthData]
                    public Task UpdateAsync(string id, List<ProductEntity> items) => Task.CompletedTask;

                    [HttpPatch("patch")]
                    public IActionResult PatchAction(ProductEntity[] items) => null!;

                    [HttpDelete("del/{id}")]
                    public ActionResult DeleteAction(string id) => null!;

                    [HttpHead("head")]
                    public ValueTask HeadAction() => ValueTask.CompletedTask;

                    [HttpOptions("opts")]
                    public IResult OptionsAction() => null!;

                    [CustomVerb("custom")]
                    public void CustomVerbAction() { }

                    // Implicit GET from controller route prefix + convention-based mediator match (SearchOrdersQuery)
                    public string SearchAsync(int limit = 20) => "";
                }

                // ---- Controller 2: GenericCrudPermissionAttribute + generic entity base ----
                [Controller]
                [GenericCrudPermission]
                public sealed class CatalogController : GenericCrudBase<ProductEntity>
                {
                    [HttpGet("catalog")]
                    public ProductEntity List() => new();

                    [HttpPost("catalog")]
                    public void Add() { }

                    [HttpPut("catalog")]
                    public void Edit() { }

                    [HttpDelete("catalog")]
                    public void Remove() { }

                    [HttpHead("catalog")]
                    public void Check() { }
                }

                // ---- Controller 3: Name suffix convention + explicit CRUD permissions + SkipPermissionCheck + no routes ----
                public sealed class InventoryController
                {
                    [HttpGet]
                    [GenericCrudPermission(ReadPermission = "Inv.CustomRead")]
                    public string Index() => "";

                    [HttpPost]
                    [GenericCrudPermission(PermissionPrefix = "Warehouse")]
                    public void CreateItem() { }

                    [HttpDelete]
                    [GenericCrudPermission(SkipPermissionCheck = true)]
                    public void SkipPermDelete() { }

                    [Route("explicit-route/[action]")]
                    public string ImplicitGetFromRoute() => "";
                }
                """, siblingDll);

            MApiSecurityGraph graph = OfflineAssemblySecurityGraphBuilder.BuildFromAssembly(mainDll);

            graph.ApplicationName.Should().Be("RichOfflineApi");
            graph.Posture.EnvironmentName.Should().Be("Production");
            graph.Endpoints.Should().NotBeEmpty();

            // Ignored controllers/methods should NOT appear
            graph.Endpoints.Should().NotContain(e => (e.Transport.ControllerTypeName ?? string.Empty).Contains("IgnoredNonController"));
            graph.Endpoints.Should().NotContain(e => e.Transport.ActionMethodName == "NotAnAction");
            graph.Endpoints.Should().NotContain(e => e.Transport.ActionMethodName == "Dispose");

            // Check OrdersController.CreateAsync
            MApiSecurityEndpointNode createNode = graph.Endpoints.Single(e => e.EndpointId == "POST /api/Orders/create");
            createNode.Transport.RequestBodyTypeName.Should().Contain("CreateOrderCommand");
            createNode.Transport.ResponseTypeName.Should().Contain("ProductEntity");
            createNode.Transport.ExposesSensitiveEntityDirectly.Should().BeTrue();
            createNode.Transport.Parameters.Should().NotContain(p => p.Name == "injected" || p.Name == "ct" || p.Name == "http" || p.Name == "principal");
            createNode.Transport.Parameters.Should().Contain(p => p.Name == "pageIndex" && p.IsPaginationParameter && p.IsOptional);
            createNode.Transport.Parameters.Should().Contain(p => p.Name == "traceId" && p.Source == "Header");
            createNode.Transport.Parameters.Should().Contain(p => p.Name == "cmd" && p.Source == "Body" && p.IsSensitive);

            createNode.EndpointAuth.HasAuthorizeAttribute.Should().BeTrue();
            createNode.EndpointAuth.Roles.Should().Contain(["User", "Admin"]);
            createNode.EndpointAuth.Policies.Should().Contain("BasePolicy");
            createNode.EndpointAuth.Permissions.Should().Contain(p => p.PermissionName == "Orders.Create" && p.SourceAttribute == "AuthorizePermissionAttribute");
            createNode.EndpointAuth.Permissions.Should().Contain(p => p.PermissionName == "Write" && p.BitmaskValue == 2 && p.SourceAttribute == "PermissionAttribute");
            createNode.EndpointAuth.IsOwnerScoped.Should().BeTrue();
            createNode.EndpointAuth.OwnerPropertyName.Should().Be("CreatorId");
            createNode.EndpointAuth.OwnerRouteParameterName.Should().Be("id");

            createNode.Mediator.Should().NotBeNull();
            createNode.Mediator!.HasMAuthorize.Should().BeTrue();
            createNode.Mediator.ImplementsTenantRequest.Should().BeTrue();
            createNode.Mediator.Roles.Should().Contain(["OrderAdmin", "Manager"]);
            createNode.Mediator.Permissions.Should().Contain(["Orders.Create", "Orders.View"]);
            createNode.Mediator.Policy.Should().Be("OrderPolicy");

            createNode.ValidationAndStorage.MappedEntityTypeName.Should().Contain("ProductEntity");
            createNode.ValidationAndStorage.SensitivePropertyNames.Should().Contain(["CustomerEmail", "SecretCost"]);
            createNode.ValidationAndStorage.FieldConstraints.Should().Contain(c => c.FieldPath == "Title" && c.IsNotNull && c.MinLength == 3 && c.MaxLength == 120);
            createNode.ValidationAndStorage.FieldConstraints.Should().Contain(c => c.FieldPath == "Code" && c.MinLength == 2 && c.MaxLength == 64 && c.RegexPattern == "^[A-Z0-9]+$");
            createNode.ValidationAndStorage.FieldConstraints.Should().Contain(c => c.FieldPath == "Amount" && c.GreaterThanOrEqual == 1m && c.LessThanOrEqual == 9999m);
            createNode.ValidationAndStorage.FieldConstraints.Should().Contain(c => c.FieldPath == "CustomerEmail" && c.IsEmail && c.IsSensitive);

            createNode.RuleEngineAndSinks.Should().NotBeNull();
            createNode.RuleEngineAndSinks!.WorkflowNames.Should().BeEquivalentTo(["order-workflow", "risk-workflow"]);

            // Check absolute route + public/allow-anonymous + route param extraction
            MApiSecurityEndpointNode absNode = graph.Endpoints.Single(e => e.EndpointId == "GET /absolute/path/{id:guid}/{*slug}");
            absNode.EndpointAuth.HasPublicEndpointAttribute.Should().BeTrue();
            absNode.EndpointAuth.PublicEndpointReason.Should().Be("Public detail");
            absNode.EndpointAuth.HasAllowAnonymous.Should().BeTrue();
            absNode.EndpointAuth.RequiresTenantIsolation.Should().BeFalse();
            absNode.Transport.Parameters.Should().Contain(p => p.Name == "id" && p.Source == "Route");
            absNode.Transport.Parameters.Should().Contain(p => p.Name == "slug" && p.Source == "Route");
            absNode.Transport.Parameters.Should().Contain(p => p.Name == "apiKey" && p.IsSensitive);
            absNode.Transport.Parameters.Should().Contain(p => p.Name == "pageSize" && p.IsPaginationParameter && p.IsOptional);

            // Check PUT / PATCH entity binding + CustomAuthData
            MApiSecurityEndpointNode putNode = graph.Endpoints.Single(e => e.EndpointId == "PUT /api/Orders/{id}");
            putNode.Transport.BindsEntityDirectly.Should().BeTrue();
            putNode.Transport.ResponseTypeName.Should().BeNull();
            putNode.EndpointAuth.Roles.Should().Contain("Auditor");
            putNode.EndpointAuth.Policies.Should().Contain("AuditPolicy");

            MApiSecurityEndpointNode patchNode = graph.Endpoints.Single(e => e.EndpointId == "PATCH /api/Orders/patch");
            patchNode.Transport.BindsEntityDirectly.Should().BeTrue();
            patchNode.Transport.ResponseTypeName.Should().BeNull();

            // Check CustomVerbAttribute (multiple verbs)
            graph.Endpoints.Should().Contain(e => e.EndpointId == "OPTIONS /api/Orders/custom");
            graph.Endpoints.Should().Contain(e => e.EndpointId == "HEAD /api/Orders/custom");

            // Check convention-based mediator match (SearchAsync -> SearchOrdersQuery)
            MApiSecurityEndpointNode searchNode = graph.Endpoints.Single(e => e.EndpointId == "GET /api/Orders");
            searchNode.Mediator.Should().NotBeNull();
            searchNode.Mediator!.RequestTypeName.Should().Contain("SearchOrdersQuery");

            // Check CatalogController GenericCrudPermission with generic base entity stripping "Entity"
            graph.Endpoints.Single(e => e.EndpointId == "GET /catalog").EndpointAuth.Permissions
                .Should().Contain(p => p.PermissionName == "Product.View");
            graph.Endpoints.Single(e => e.EndpointId == "POST /catalog").EndpointAuth.Permissions
                .Should().Contain(p => p.PermissionName == "Product.Create");
            graph.Endpoints.Single(e => e.EndpointId == "PUT /catalog").EndpointAuth.Permissions
                .Should().Contain(p => p.PermissionName == "Product.Update");
            graph.Endpoints.Single(e => e.EndpointId == "DELETE /catalog").EndpointAuth.Permissions
                .Should().Contain(p => p.PermissionName == "Product.Delete");
            graph.Endpoints.Single(e => e.EndpointId == "HEAD /catalog").EndpointAuth.Permissions
                .Should().Contain(p => p.PermissionName == "Product.View");

            // Check InventoryController explicit / prefix / skip / explicit route
            graph.Endpoints.Single(e => e.EndpointId == "GET /Inventory/Index").EndpointAuth.Permissions
                .Should().Contain(p => p.PermissionName == "Inv.CustomRead");
            graph.Endpoints.Single(e => e.EndpointId == "POST /Inventory/CreateItem").EndpointAuth.Permissions
                .Should().Contain(p => p.PermissionName == "Warehouse.Create");
            graph.Endpoints.Single(e => e.EndpointId == "DELETE /Inventory/SkipPermDelete").EndpointAuth.Permissions
                .Should().BeEmpty();
            graph.Endpoints.Should().Contain(e => e.EndpointId == "GET /explicit-route/ImplicitGetFromRoute");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public void BuildFromAssembly_ShadowPublicAndOwnerAttributes_ShouldResolveByAttributeName()
    {
        string tempDir = CreateTempDir();
        try
        {
            string dll = CompileAssembly(tempDir, "ShadowAttrApi", """
                using System;

                namespace ShadowAttrApi;

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class MPublicEndpointAttribute(string reason) : Attribute
                {
                    public string Reason { get; } = reason;
                }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class MOwnerScopedAttribute : Attribute
                {
                    public string OwnerPropertyName { get; set; } = "UserId";
                    public string RouteParameterName { get; set; } = "userId";
                }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpGetAttribute(string? template = null) : Attribute
                {
                    public string? Template { get; } = template;
                }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class GenericCrudPermissionAttribute : Attribute { }

                public sealed class ShadowController
                {
                    [HttpGet("pub")]
                    [MPublicEndpoint("Shadow reason")]
                    public string Pub() => "";

                    [HttpGet("owned/{userId}")]
                    [MOwnerScoped]
                    [GenericCrudPermission]
                    public string Owned(string userId) => "";
                }
                """);

            MApiSecurityGraph graph = OfflineAssemblySecurityGraphBuilder.BuildFromAssembly(dll);
            MApiSecurityEndpointNode pub = graph.Endpoints.Single(e => e.EndpointId == "GET /pub");
            pub.EndpointAuth.HasPublicEndpointAttribute.Should().BeTrue();
            pub.EndpointAuth.PublicEndpointReason.Should().Be("Shadow reason");

            MApiSecurityEndpointNode owned = graph.Endpoints.Single(e => e.EndpointId == "GET /owned/{userId}");
            owned.EndpointAuth.IsOwnerScoped.Should().BeTrue();
            owned.EndpointAuth.OwnerPropertyName.Should().Be("UserId");
            owned.EndpointAuth.OwnerRouteParameterName.Should().Be("userId");
            owned.EndpointAuth.Permissions.Should().Contain(p => p.PermissionName == "Shadow.View");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }
}
