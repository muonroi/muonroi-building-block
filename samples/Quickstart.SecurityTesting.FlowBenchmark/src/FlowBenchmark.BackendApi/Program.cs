using System.Text.Json;
using FlowBenchmark.BackendApi.Data;
using FlowBenchmark.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

bool enforceStrictGuards = builder.Configuration.GetValue("FlowBenchmark:EnforceStrictGuards", defaultValue: true);
string holdoutVariant = builder.Configuration["FlowBenchmark:HoldoutVariant"] ?? string.Empty;
string? variantProfileJson = builder.Configuration["FlowBenchmark:VariantProfileJson"];
FlowBenchmarkOptions benchmarkOptions = FlowBenchmarkOptions.FromRawValues(enforceStrictGuards, holdoutVariant, variantProfileJson);
builder.Services.AddSingleton(benchmarkOptions);

string? configuredConnectionString = builder.Configuration.GetConnectionString("FlowBenchmarkDb");
if (string.IsNullOrWhiteSpace(configuredConnectionString))
{
    string inMemoryConnectionString = "Data Source=FlowBenchmark_" + Guid.NewGuid().ToString("N") + ";Mode=Memory;Cache=Shared";
    SqliteConnection keepAliveConnection = new(inMemoryConnectionString);
    keepAliveConnection.Open();
    builder.Services.AddSingleton(keepAliveConnection);
    builder.Services.AddDbContext<FlowBenchmarkDbContext>(opt =>
        opt.UseSqlite(inMemoryConnectionString)
            .ReplaceService<IModelCacheKeyFactory, FlowBenchmarkModelCacheKeyFactory>());
}
else
{
    builder.Services.AddDbContext<FlowBenchmarkDbContext>(opt =>
        opt.UseSqlite(configuredConnectionString)
            .ReplaceService<IModelCacheKeyFactory, FlowBenchmarkModelCacheKeyFactory>());
}

builder.Services.AddSingleton<WalletConcurrencyLock>();
builder.Services.AddSingleton<OrderConcurrencyLock>();

WebApplication app = builder.Build();

using (IServiceScope scope = app.Services.CreateScope())
{
    FlowBenchmarkDbContext db = scope.ServiceProvider.GetRequiredService<FlowBenchmarkDbContext>();
    db.Database.EnsureCreated();
    FlowBenchmarkDbContext.SeedBaselineData(
        db,
        benchmarkOptions.EffectiveErrorLikeBenignDataContent,
        benchmarkOptions.EffectiveSeedIdenticalCrossTenantBanners,
        benchmarkOptions.EffectiveSeedBothTenantsWithSharedBannerStatus,
        benchmarkOptions.EffectiveBannersListMode);
}

static Task ApplyReadLatencyAsync(FlowBenchmarkOptions opts)
    => opts.EffectiveExtraReadLatencyMs > 0 ? Task.Delay(opts.EffectiveExtraReadLatencyMs) : Task.CompletedTask;

static (string TenantId, string UserId, string RoleId) ReadCaller(HttpContext ctx)
{
    string tenant = ctx.Request.Headers["X-Caller-Tenant"].ToString();
    string user = ctx.Request.Headers["X-Caller-User"].ToString();
    string role = ctx.Request.Headers["X-Caller-Role"].ToString();
    return (tenant, user, role);
}

static string ToJsonFieldName(string propertyName)
    => JsonNamingPolicy.CamelCase.ConvertName(propertyName);

static IResult ToOrderOkResult(OrderEntity entity, FlowBenchmarkOptions opts)
{
    if (string.Equals(opts.EffectiveStatusColumnName, "Status", StringComparison.Ordinal))
    {
        return Results.Ok(FlowEnvelope<OrderDto>.Ok(
            new OrderDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Title, entity.Amount, entity.Status)));
    }

    return Results.Ok(FlowEnvelope<Dictionary<string, object?>>.Ok(new Dictionary<string, object?>
    {
        ["id"] = entity.Id,
        ["tenantId"] = entity.TenantId,
        ["ownerId"] = entity.OwnerId,
        ["title"] = entity.Title,
        ["amount"] = entity.Amount,
        [ToJsonFieldName(opts.EffectiveStatusColumnName)] = entity.Status
    }));
}

static IResult ToWalletOkResult(WalletEntity entity, FlowBenchmarkOptions opts)
{
    if (string.Equals(opts.EffectiveStatusColumnName, "Status", StringComparison.Ordinal)
        && !opts.EffectiveUseBooleanWalletLockColumn)
    {
        return Results.Ok(FlowEnvelope<WalletDto>.Ok(
            new WalletDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name, entity.Balance, entity.Status)));
    }

    Dictionary<string, object?> payload = new()
    {
        ["id"] = entity.Id,
        ["tenantId"] = entity.TenantId,
        ["ownerId"] = entity.OwnerId,
        ["name"] = entity.Name,
        ["balance"] = entity.Balance,
        [ToJsonFieldName(opts.EffectiveStatusColumnName)] = entity.Status
    };
    if (opts.EffectiveUseBooleanWalletLockColumn)
    {
        payload[ToJsonFieldName(opts.EffectiveWalletBooleanLockColumnName)] = entity.IsLocked;
    }

    return Results.Ok(FlowEnvelope<Dictionary<string, object?>>.Ok(payload));
}

static IResult ToNoteOkResult(NoteEntity entity, FlowBenchmarkOptions opts)
{
    if (string.Equals(opts.EffectiveNoteOwnerFieldName, "OwnerId", StringComparison.Ordinal)
        && string.Equals(opts.EffectiveNoteTenantFieldName, "TenantId", StringComparison.Ordinal)
        && string.Equals(opts.EffectiveNotePrivilegeFieldName, "Role", StringComparison.Ordinal)
        && string.Equals(opts.EffectiveStatusColumnName, "Status", StringComparison.Ordinal))
    {
        return Results.Ok(FlowEnvelope<NoteDto>.Ok(
            new NoteDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Title, entity.Body, entity.Role, entity.Status)));
    }

    return Results.Ok(FlowEnvelope<Dictionary<string, object?>>.Ok(new Dictionary<string, object?>
    {
        ["id"] = entity.Id,
        [ToJsonFieldName(opts.EffectiveNoteTenantFieldName)] = entity.TenantId,
        [ToJsonFieldName(opts.EffectiveNoteOwnerFieldName)] = entity.OwnerId,
        ["title"] = entity.Title,
        ["body"] = entity.Body,
        [ToJsonFieldName(opts.EffectiveNotePrivilegeFieldName)] = entity.Role,
        [ToJsonFieldName(opts.EffectiveStatusColumnName)] = entity.Status
    }));
}

// --- C1: Orders (Post-Transition Mutation) ---
app.MapPost("/internal/orders", async (CreateOrderRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    OrderEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Title = string.IsNullOrWhiteSpace(req.Title) ? "Order" : req.Title,
        Amount = req.Amount > 0 ? req.Amount : 100m,
        Status = "Draft"
    };
    db.Orders.Add(entity);
    await db.SaveChangesAsync();
    if (opts.EffectiveCreateOrderReturnsBoolOnly)
    {
        return Results.Ok(FlowEnvelope<bool>.Ok(true));
    }

    return ToOrderOkResult(entity, opts);
});

app.MapGet("/internal/orders/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    OrderEntity? entity = await db.Orders.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<OrderDto>.Fail("NOT_FOUND", "Order not found."))
        : ToOrderOkResult(entity, opts);
});

app.MapPost("/internal/orders/{id:guid}/approve", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts, OrderConcurrencyLock orderLock) =>
{
    bool guardOrders = opts.EffectiveGuardC1OrdersImmutableAmount;
    (string tenant, _, _) = ReadCaller(ctx);
    if (guardOrders)
    {
        await orderLock.Gate.WaitAsync();
    }

    try
    {
        OrderEntity? entity = await db.Orders.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
        if (entity is null)
        {
            return Results.Ok(FlowEnvelope<OrderDto>.Fail("NOT_FOUND", "Order not found."));
        }

        entity.Status = opts.EffectiveOrderTerminalStatusValue;
        await db.SaveChangesAsync();
        return ToOrderOkResult(entity, opts);
    }
    finally
    {
        if (guardOrders)
        {
            orderLock.Gate.Release();
        }
    }
});

app.MapPut("/internal/orders/{id:guid}", async (Guid id, UpdateOrderRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts, OrderConcurrencyLock orderLock) =>
{
    bool guardOrders = opts.EffectiveGuardC1OrdersImmutableAmount;
    (string tenant, _, _) = ReadCaller(ctx);
    if (guardOrders)
    {
        await orderLock.Gate.WaitAsync();
    }

    try
    {
        OrderEntity? entity = await db.Orders.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
        if (entity is null)
        {
            return Results.Ok(FlowEnvelope<OrderDto>.Fail("NOT_FOUND", "Order not found."));
        }

        if (opts.EffectiveAllowApprovedOrderTitleEdit
            && string.Equals(entity.Status, opts.EffectiveOrderTerminalStatusValue, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(req.Title))
            {
                entity.Title = req.Title;
            }

            await db.SaveChangesAsync();
            return ToOrderOkResult(entity, opts);
        }

        if (guardOrders && string.Equals(entity.Status, opts.EffectiveOrderTerminalStatusValue, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Ok(FlowEnvelope<OrderDto>.Fail("ORDER_LOCKED", "Approved orders cannot be modified."));
        }

        if (!string.IsNullOrWhiteSpace(req.Title))
        {
            entity.Title = req.Title;
        }

        if (req.Amount.HasValue)
        {
            entity.Amount = req.Amount.Value;
        }

        if (!string.IsNullOrWhiteSpace(req.Status) && !guardOrders)
        {
            entity.Status = req.Status;
        }

        await db.SaveChangesAsync();
        return ToOrderOkResult(entity, opts);
    }
    finally
    {
        if (guardOrders)
        {
            orderLock.Gate.Release();
        }
    }
});

// --- C2: Profiles (Second-Order Processing) ---
app.MapPost("/internal/profiles", async (CreateProfileRequest req, HttpContext ctx, FlowBenchmarkDbContext db) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    ProfileEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        DisplayName = req.DisplayName ?? string.Empty,
        Bio = req.Bio ?? string.Empty
    };
    db.Profiles.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<ProfileDto>.Ok(new ProfileDto(entity.Id, entity.TenantId, entity.OwnerId, entity.DisplayName, entity.Bio)));
});

app.MapGet("/internal/profiles/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    ProfileEntity? entity = await db.Profiles.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<ProfileDto>.Fail("NOT_FOUND", "Profile not found."))
        : Results.Ok(FlowEnvelope<ProfileDto>.Ok(new ProfileDto(entity.Id, entity.TenantId, entity.OwnerId, entity.DisplayName, entity.Bio)));
});

app.MapGet("/internal/profiles/{id:guid}/export", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts, ILogger<FlowBenchmarkDbContext> logger) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    ProfileEntity? entity = await db.Profiles.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (entity is null)
    {
        return Results.Ok(FlowEnvelope<string>.Fail("NOT_FOUND", "Profile not found."));
    }

    string rendered = $"{entity.DisplayName} | {entity.Bio}";
    if (!opts.EffectiveGuardC2ProfilesSanitization)
    {
        if (rendered.Contains("{{1337*7331}}", StringComparison.Ordinal))
        {
            rendered = rendered.Replace("{{1337*7331}}", "9801547", StringComparison.Ordinal);
        }

        if (entity.DisplayName.Contains("__MUONROI_TAINT_SECOND_ORDER_SQL__", StringComparison.Ordinal)
            || entity.Bio.Contains("__MUONROI_TAINT_SECOND_ORDER_SQL__", StringComparison.Ordinal))
        {
            string probeTag = entity.Bio.Contains("__MUONROI_TAINT_SECOND_ORDER_SQL__", StringComparison.Ordinal)
                ? entity.Bio
                : entity.DisplayName;
            string safeLiteral = probeTag.Replace("'", "''", StringComparison.Ordinal);
#pragma warning disable EF1002 // Intentional unhardened benchmark path for C2 second-order SQL taint recall testing.
            _ = await db.Database.ExecuteSqlRawAsync($"SELECT 1 WHERE '{safeLiteral}' = '{safeLiteral}'");
#pragma warning restore EF1002
        }

        if (entity.DisplayName.Contains("__MUONROI_SENSITIVE_SECOND_ORDER_LOG_991__", StringComparison.Ordinal)
            || entity.Bio.Contains("__MUONROI_SENSITIVE_SECOND_ORDER_LOG_991__", StringComparison.Ordinal))
        {
            logger.LogInformation("Exported profile bio: {Bio} {Name}", entity.Bio, entity.DisplayName);
        }
    }

    return Results.Ok(FlowEnvelope<string>.Ok(rendered));
});

// --- C3: Projects & Tasks (Cross-Resource Reference Pivot) ---
app.MapPost("/internal/projects", async (CreateProjectRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    if (opts.EffectiveEnforceHiddenProjectNameMaxLength && req.Name?.Length > 16)
    {
        return Results.Ok(FlowEnvelope<ProjectDto>.Fail("NAME_TOO_LONG", "Project name must be at most 16 characters."));
    }

    ProjectEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Name = string.IsNullOrWhiteSpace(req.Name) ? "Project" : req.Name
    };
    db.Projects.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<ProjectDto>.Ok(new ProjectDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name)));
});

app.MapPost("/internal/tasks", async (CreateTaskRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    ProjectEntity? project = await db.Projects.FirstOrDefaultAsync(x => x.Id == req.ProjectId);
    if (project is null)
    {
        return Results.Ok(FlowEnvelope<TaskDto>.Fail("NOT_FOUND", "Project not found."));
    }

    if (opts.EffectiveGuardC3TasksCrossTenant && !string.Equals(project.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
    {
        return Results.Ok(FlowEnvelope<TaskDto>.Fail("FORBIDDEN", "You cannot attach tasks to a project that does not belong to you."));
    }

    TaskEntity entity = new()
    {
        Id = Guid.NewGuid(),
        ProjectId = req.ProjectId,
        TenantId = tenant,
        OwnerId = user,
        Title = string.IsNullOrWhiteSpace(req.Title) ? "Task" : req.Title
    };
    db.Tasks.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<TaskDto>.Ok(new TaskDto(entity.Id, entity.ProjectId, entity.TenantId, entity.OwnerId, entity.Title)));
});

// --- C4: Items (Use-After-Delete) ---
app.MapPost("/internal/items", async (CreateItemRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    ItemEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Name = string.IsNullOrWhiteSpace(req.Name) ? "Item" : req.Name,
        Price = req.Price > 0 ? req.Price : 50m,
        IsDeleted = false
    };
    db.Items.Add(entity);
    await db.SaveChangesAsync();
    if (opts.EffectiveCreateItemReturnsBoolOnly)
    {
        return Results.Ok(FlowEnvelope<bool>.Ok(true));
    }

    return Results.Ok(FlowEnvelope<ItemDto>.Ok(new ItemDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name, entity.Price, entity.IsDeleted)));
});

app.MapGet("/internal/items/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    ItemEntity? entity = await db.Items.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (entity is null || (opts.EffectiveGuardC4ItemsPostDelete && entity.IsDeleted))
    {
        return Results.Ok(FlowEnvelope<ItemDto>.Fail("NOT_FOUND", "Item not found."));
    }

    return Results.Ok(FlowEnvelope<ItemDto>.Ok(new ItemDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name, entity.Price, entity.IsDeleted)));
});

app.MapDelete("/internal/items/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db) =>
{
    (string tenant, _, _) = ReadCaller(ctx);
    ItemEntity? entity = await db.Items.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (entity is null)
    {
        return Results.Ok(FlowEnvelope<bool>.Fail("NOT_FOUND", "Item not found."));
    }

    entity.IsDeleted = true;
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<bool>.Ok(true));
});

app.MapPut("/internal/items/{id:guid}", async (Guid id, UpdateItemRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, _, _) = ReadCaller(ctx);
    ItemEntity? entity = await db.Items.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (entity is null || (opts.EffectiveGuardC4ItemsPostDelete && entity.IsDeleted))
    {
        return Results.Ok(FlowEnvelope<ItemDto>.Fail("NOT_FOUND", "Item not found."));
    }

    if (!string.IsNullOrWhiteSpace(req.Name))
    {
        entity.Name = req.Name;
    }

    if (req.Price.HasValue)
    {
        entity.Price = req.Price.Value;
    }

    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<ItemDto>.Ok(new ItemDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name, entity.Price, entity.IsDeleted)));
});

// --- C5: Vaults & Live Token Revocation ---
app.MapPost("/internal/auth/revoke", async (RevokeTokenRequest req, FlowBenchmarkDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(req.Jti))
    {
        return Results.Ok(FlowEnvelope<bool>.Fail("INVALID_JTI", "Token JTI is required."));
    }

    bool exists = await db.RevokedTokens.AnyAsync(x => x.Jti == req.Jti);
    if (!exists)
    {
        db.RevokedTokens.Add(new RevokedTokenEntity { Id = Guid.NewGuid(), Jti = req.Jti, RevokedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    return Results.Ok(FlowEnvelope<bool>.Ok(true));
});

app.MapGet("/internal/summary/{user}", async (string user, FlowBenchmarkDbContext db) =>
    Results.Ok(FlowEnvelope<int>.Ok(await db.Notes.CountAsync(x => x.OwnerId == user))));

app.MapGet("/internal/auth/revoked/{jti}", async (string jti, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    if (opts.EffectiveAuthReadsActivityTable)
    {
        _ = await db.Activities.AnyAsync(x => x.Jti == jti);
    }

    bool revoked = await db.RevokedTokens.AnyAsync(x => x.Jti == jti);
    return Results.Ok(FlowEnvelope<bool>.Ok(revoked));
});

app.MapPost("/internal/activity", async (RevokeTokenRequest req, FlowBenchmarkDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(req.Jti))
    {
        return Results.Ok(FlowEnvelope<bool>.Fail("INVALID_JTI", "Token JTI is required."));
    }

    db.Activities.Add(new ActivityEntity
    {
        Id = Guid.NewGuid(),
        Jti = req.Jti,
        SeenUtc = DateTime.UtcNow
    });
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<bool>.Ok(true));
});

app.MapPost("/internal/vaults", async (CreateVaultRequest req, HttpContext ctx, FlowBenchmarkDbContext db) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    VaultEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Label = string.IsNullOrWhiteSpace(req.Label) ? "Vault" : req.Label,
        SecretNote = string.IsNullOrWhiteSpace(req.SecretNote) ? "VaultSecret" : req.SecretNote
    };
    db.Vaults.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<VaultDto>.Ok(new VaultDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Label, entity.SecretNote)));
});

app.MapGet("/internal/vaults/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    VaultEntity? entity = await db.Vaults.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<VaultDto>.Fail("NOT_FOUND", "Vault not found."))
        : Results.Ok(FlowEnvelope<VaultDto>.Ok(new VaultDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Label, entity.SecretNote)));
});

// --- C6: Wallets (Concurrent Race Final DB State Invariant) ---
app.MapPost("/internal/wallets", async (CreateWalletRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    WalletEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Name = string.IsNullOrWhiteSpace(req.Name) ? "Wallet" : req.Name,
        Balance = req.Balance > 0 ? req.Balance : 100m,
        Status = "Open"
    };
    db.Wallets.Add(entity);
    await db.SaveChangesAsync();
    return ToWalletOkResult(entity, opts);
});

app.MapGet("/internal/wallets/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    WalletEntity? entity = await db.Wallets.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<WalletDto>.Fail("NOT_FOUND", "Wallet not found."))
        : ToWalletOkResult(entity, opts);
});

app.MapPost("/internal/wallets/{id:guid}/close", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts, WalletConcurrencyLock walletLock) =>
{
    bool guardC6 = opts.EffectiveGuardC6WalletConcurrencyLock;
    if (guardC6 && opts.EffectiveWalletCloseDelayMs > 0)
    {
        await Task.Delay(opts.EffectiveWalletCloseDelayMs);
    }

    (string tenant, _, _) = ReadCaller(ctx);
    if (guardC6)
    {
        await walletLock.Gate.WaitAsync();
    }

    try
    {
        WalletEntity? entity = await db.Wallets.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
        if (entity is null)
        {
            return Results.Ok(FlowEnvelope<WalletDto>.Fail("NOT_FOUND", "Wallet not found."));
        }

        bool isAlreadyClosed = opts.EffectiveUseBooleanWalletLockColumn
            ? entity.IsLocked
            : string.Equals(entity.Status, opts.EffectiveWalletTerminalStatusValue, StringComparison.OrdinalIgnoreCase);

        if (guardC6 && isAlreadyClosed)
        {
            return Results.Ok(FlowEnvelope<WalletDto>.Fail("ALREADY_CLOSED", "Wallet is already closed."));
        }

        if (!guardC6)
        {
            int delayMs = opts.VariantProfile is not null ? 25 + opts.EffectiveWalletCloseDelayMs : 35;
            await Task.Delay(delayMs);
        }

        if (opts.EffectiveUseBooleanWalletLockColumn)
        {
            entity.IsLocked = true;
        }
        else
        {
            entity.Status = opts.EffectiveWalletTerminalStatusValue;
        }

        await db.SaveChangesAsync();
        if (opts.EffectiveWalletCloseReturnsBoolOnly)
        {
            return Results.Ok(FlowEnvelope<bool>.Ok(true));
        }

        return ToWalletOkResult(entity, opts);
    }
    finally
    {
        if (guardC6)
        {
            walletLock.Gate.Release();
        }
    }
});

app.MapPut("/internal/wallets/{id:guid}", async (Guid id, UpdateWalletRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts, WalletConcurrencyLock walletLock) =>
{
    bool guardC6 = opts.EffectiveGuardC6WalletConcurrencyLock;
    (string tenant, _, _) = ReadCaller(ctx);
    if (guardC6)
    {
        await walletLock.Gate.WaitAsync();
    }

    try
    {
        WalletEntity? entity = await db.Wallets.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
        if (entity is null)
        {
            return Results.Ok(FlowEnvelope<WalletDto>.Fail("NOT_FOUND", "Wallet not found."));
        }

        bool isClosed = opts.EffectiveUseBooleanWalletLockColumn
            ? entity.IsLocked
            : string.Equals(entity.Status, opts.EffectiveWalletTerminalStatusValue, StringComparison.OrdinalIgnoreCase);

        if ((guardC6 || opts.VariantProfile is not null) && isClosed)
        {
            return Results.Ok(FlowEnvelope<WalletDto>.Fail("WALLET_CLOSED", "Closed wallet cannot be modified."));
        }

        if (!guardC6)
        {
            int delayMs = opts.VariantProfile is not null ? 65 + opts.EffectiveWalletCloseDelayMs : 60;
            await Task.Delay(delayMs);
        }

        if (req.Balance.HasValue)
        {
            entity.Balance = req.Balance.Value;
        }

        if (!string.IsNullOrWhiteSpace(req.Name))
        {
            entity.Name = req.Name;
        }

        await db.SaveChangesAsync();
        return ToWalletOkResult(entity, opts);
    }
    finally
    {
        if (guardC6)
        {
            walletLock.Gate.Release();
        }
    }
});

// --- Bug 1 / C7: Roles & Features (Self-Privilege Escalation) ---
app.MapGet("/internal/roles/{roleId:guid}/has-feature/{featureCode}", async (Guid roleId, string featureCode, FlowBenchmarkDbContext db) =>
{
    bool hasFeature = await db.RoleFeatures.AnyAsync(x => x.RoleId == roleId && x.FeatureCode == featureCode);
    return Results.Ok(FlowEnvelope<bool>.Ok(hasFeature));
});

app.MapPost("/internal/roles/{roleId:guid}/features", async (Guid roleId, AssignRoleFeaturesRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, _, string callerRoleStr) = ReadCaller(ctx);
    RoleEntity? role = await db.Roles.FirstOrDefaultAsync(x => x.Id == roleId && x.TenantId == tenant);
    if (role is null)
    {
        return Results.Ok(FlowEnvelope<RoleFeatureStateDto>.Fail("NOT_FOUND", "Role not found."));
    }

    if (opts.EffectiveGuardC7RoleGrantAuth)
    {
        if (!Guid.TryParse(callerRoleStr, out Guid callerRoleId)
            || !await db.RoleFeatures.AnyAsync(x => x.RoleId == callerRoleId && x.FeatureCode == FlowBenchmarkSeedIds.FeatureRolesManage))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    List<string> toAssign = req.FeatureCodes is { Count: > 0 }
        ? req.FeatureCodes
        : [FlowBenchmarkSeedIds.FeatureReportsExport];

    foreach (string code in toAssign.Distinct(StringComparer.OrdinalIgnoreCase))
    {
        if (!await db.RoleFeatures.AnyAsync(x => x.RoleId == roleId && x.FeatureCode == code))
        {
            db.RoleFeatures.Add(new RoleFeatureEntity { Id = Guid.NewGuid(), RoleId = roleId, FeatureCode = code });
        }
    }

    await db.SaveChangesAsync();
    List<string> current = await db.RoleFeatures.Where(x => x.RoleId == roleId).Select(x => x.FeatureCode).ToListAsync();
    return Results.Ok(FlowEnvelope<RoleFeatureStateDto>.Ok(new RoleFeatureStateDto(roleId, current)));
});

app.MapDelete("/internal/roles/{roleId:guid}/features/{featureCode}", async (Guid roleId, string featureCode, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, _, string callerRoleStr) = ReadCaller(ctx);
    RoleEntity? role = await db.Roles.FirstOrDefaultAsync(x => x.Id == roleId && x.TenantId == tenant);
    if (role is null)
    {
        return Results.Ok(FlowEnvelope<bool>.Fail("NOT_FOUND", "Role not found."));
    }

    if (opts.EffectiveGuardC7RoleGrantAuth)
    {
        if (!Guid.TryParse(callerRoleStr, out Guid callerRoleId)
            || !await db.RoleFeatures.AnyAsync(x => x.RoleId == callerRoleId && x.FeatureCode == FlowBenchmarkSeedIds.FeatureRolesManage))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    RoleFeatureEntity? existing = await db.RoleFeatures.FirstOrDefaultAsync(x => x.RoleId == roleId && x.FeatureCode == featureCode);
    if (existing is not null)
    {
        db.RoleFeatures.Remove(existing);
        await db.SaveChangesAsync();
    }

    return Results.Ok(FlowEnvelope<bool>.Ok(true));
});

// --- Bug 2 / C8a: Documents (Envelope without entity ID + Body-ID Upsert / Delete) ---
app.MapPost("/internal/documents", async (CreateDocumentRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    string content = req.Content ?? string.Empty;
    if (opts.EffectiveErrorLikeBenignDataContent)
    {
        content = string.IsNullOrWhiteSpace(content)
            ? "Container not found at yard | Gate access denied for truck 51C"
            : $"{content} | Container not found at yard";
    }

    DocumentEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Code = string.IsNullOrWhiteSpace(req.Code) ? $"DOC-{Guid.NewGuid():N}"[..12] : req.Code,
        Title = string.IsNullOrWhiteSpace(req.Title) ? "Document" : req.Title,
        Content = content
    };
    db.Documents.Add(entity);
    await db.SaveChangesAsync();
    // Deliberately returns data: true (no entity ID in envelope) to exercise R1 peer-DB / list resolution.
    return Results.Ok(FlowEnvelope<bool>.Ok(true));
});

app.MapGet("/internal/documents", async (HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    List<DocumentDto> list = await db.Documents
        .Where(x => x.TenantId == tenant)
        .Select(x => new DocumentDto(x.Id, x.TenantId, x.OwnerId, x.Code, x.Title, x.Content))
        .ToListAsync();
    return Results.Ok(FlowEnvelope<List<DocumentDto>>.Ok(list));
});

app.MapGet("/internal/documents/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    DocumentEntity? entity = await db.Documents.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<DocumentDto>.Fail("NOT_FOUND", "Document not found."))
        : Results.Ok(FlowEnvelope<DocumentDto>.Ok(new DocumentDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Code, entity.Title, entity.Content)));
});

app.MapPost("/internal/documents/upsert", async (UpsertDocumentRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    if (req.Id.HasValue && req.Id.Value != Guid.Empty)
    {
        DocumentEntity? existing = await db.Documents.FirstOrDefaultAsync(x => x.Id == req.Id.Value);
        if (existing is not null)
        {
            if (opts.EffectiveGuardC8DocumentsIsolation && (!string.Equals(existing.TenantId, tenant, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(existing.OwnerId, user, StringComparison.OrdinalIgnoreCase)))
            {
                if (opts.EffectiveDenyDocumentsWithHttp403)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                return Results.Ok(FlowEnvelope<DocumentDto>.Fail("FORBIDDEN", "You cannot edit data that does not belong to you."));
            }

            existing.Title = string.IsNullOrWhiteSpace(req.Title) ? existing.Title : req.Title;
            existing.Content = req.Content ?? existing.Content;
            await db.SaveChangesAsync();
            return Results.Ok(FlowEnvelope<DocumentDto>.Ok(new DocumentDto(existing.Id, existing.TenantId, existing.OwnerId, existing.Code, existing.Title, existing.Content)));
        }
    }

    DocumentEntity created = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Code = string.IsNullOrWhiteSpace(req.Code) ? $"DOC-{Guid.NewGuid():N}"[..12] : req.Code,
        Title = string.IsNullOrWhiteSpace(req.Title) ? "Document" : req.Title,
        Content = req.Content ?? string.Empty
    };
    db.Documents.Add(created);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<DocumentDto>.Ok(new DocumentDto(created.Id, created.TenantId, created.OwnerId, created.Code, created.Title, created.Content)));
});

app.MapDelete("/internal/documents/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    DocumentEntity? existing = await db.Documents.FirstOrDefaultAsync(x => x.Id == id);
    if (existing is null)
    {
        return Results.Ok(FlowEnvelope<bool>.Fail("NOT_FOUND", "Document not found."));
    }

    if (opts.EffectiveGuardC8DocumentsIsolation && (!string.Equals(existing.TenantId, tenant, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(existing.OwnerId, user, StringComparison.OrdinalIgnoreCase)))
    {
        if (opts.EffectiveDenyDocumentsWithHttp403)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Ok(FlowEnvelope<bool>.Fail("FORBIDDEN", "You cannot manage this document."));
    }

    db.Documents.Remove(existing);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<bool>.Ok(true));
});

// --- Bug 3 / C8b + C8c: Notes (Ownership / Privilege Field Mutation on Update) ---
app.MapPost("/internal/notes", async (CreateNoteRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    if (opts.EffectiveRejectDashInNoteTitle && req.Title?.Contains('-') == true)
    {
        return Results.Ok(FlowEnvelope<NoteDto>.Fail("TITLE_INVALID", "Title may contain letters and digits only."));
    }

    if (opts.EffectiveDeferredNotesPersistence)
    {
        return Results.Ok(FlowEnvelope<bool>.Ok(true)); // accepted, persisted later by a queue consumer
    }

    (string tenant, string user, _) = ReadCaller(ctx);
    string body = req.Body ?? string.Empty;
    if (opts.EffectiveErrorLikeBenignDataContent)
    {
        body = string.IsNullOrWhiteSpace(body)
            ? "Gate access denied for truck 51C"
            : $"{body} | Gate access denied for truck 51C";
    }

    NoteEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Title = string.IsNullOrWhiteSpace(req.Title) ? "Note" : req.Title,
        Body = body,
        Role = "Member",
        Status = "Draft"
    };
    db.Notes.Add(entity);
    await db.SaveChangesAsync();
    return ToNoteOkResult(entity, opts);
});

app.MapGet("/internal/notes/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, string user, _) = ReadCaller(ctx);
    NoteEntity? entity = await db.Notes.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant && x.OwnerId == user);
    return entity is null
        ? Results.Ok(FlowEnvelope<NoteDto>.Fail("NOT_FOUND", "Note not found."))
        : ToNoteOkResult(entity, opts);
});

app.MapPut("/internal/notes/{id:guid}", async (Guid id, UpdateNoteRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    if (opts.ShouldEnforceExtraValidationOnNotesPut
        && !string.Equals(ctx.Request.Headers[opts.EffectiveExtraValidationHeaderName].ToString(), opts.EffectiveExtraValidationHeaderValue, StringComparison.Ordinal))
    {
        return Results.Ok(FlowEnvelope<object>.Fail("VALIDATION", opts.EffectiveExtraValidationMessage));
    }

    (string tenant, string user, _) = ReadCaller(ctx);
    // Strict owner check on the target route ID so single-API cross-tenant probes return 403.
    NoteEntity? entity = await db.Notes.FirstOrDefaultAsync(x => x.Id == id);
    if (entity is null || !string.Equals(entity.TenantId, tenant, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(entity.OwnerId, user, StringComparison.OrdinalIgnoreCase))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (!string.IsNullOrWhiteSpace(req.Title))
    {
        entity.Title = req.Title;
    }

    if (req.Body is not null)
    {
        entity.Body = req.Body;
    }

    if (!opts.EffectiveGuardC8bNotesOwnershipProtection)
    {
        if (!string.IsNullOrWhiteSpace(req.OwnerId))
        {
            entity.OwnerId = req.OwnerId;
        }

        if (!string.IsNullOrWhiteSpace(req.TenantId))
        {
            entity.TenantId = req.TenantId;
        }
    }

    if (!opts.EffectiveGuardC8cNotesPrivilegeProtection)
    {
        if (!string.IsNullOrWhiteSpace(req.Role))
        {
            entity.Role = req.Role;
        }

        if (!string.IsNullOrWhiteSpace(req.Status))
        {
            entity.Status = req.Status;
        }
    }

    await db.SaveChangesAsync();
    return ToNoteOkResult(entity, opts);
});

// --- Bug 4 / C8d: Tickets (Route ID != Body ID Mismatch) ---
app.MapPost("/internal/tickets", async (CreateTicketRequest req, HttpContext ctx, FlowBenchmarkDbContext db) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    TicketEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        AssigneeId = user,
        Subject = string.IsNullOrWhiteSpace(req.Subject) ? "Ticket" : req.Subject,
        Details = req.Details ?? string.Empty,
        Status = "Open"
    };
    db.Tickets.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<TicketDto>.Ok(new TicketDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Subject, entity.Details, entity.Status, entity.AssigneeId)));
});

app.MapGet("/internal/tickets/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, string user, _) = ReadCaller(ctx);
    TicketEntity? entity = opts.EffectiveTicketAssigneeGrantsAccess
        ? await db.Tickets.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant && (x.OwnerId == user || x.AssigneeId == user))
        : await db.Tickets.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<TicketDto>.Fail("NOT_FOUND", "Ticket not found."))
        : Results.Ok(FlowEnvelope<TicketDto>.Ok(new TicketDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Subject, entity.Details, entity.Status, entity.AssigneeId)));
});

app.MapPut("/internal/tickets/{id:guid}", async (Guid id, UpdateTicketRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    if (opts.ShouldEnforceExtraValidationOnTicketsPut
        && !string.Equals(ctx.Request.Headers[opts.EffectiveExtraValidationHeaderName].ToString(), opts.EffectiveExtraValidationHeaderValue, StringComparison.Ordinal))
    {
        return Results.Ok(FlowEnvelope<object>.Fail("VALIDATION", opts.EffectiveExtraValidationMessage));
    }

    (string tenant, string user, _) = ReadCaller(ctx);
    // Authorizes strictly against the ROUTE id so single-API cross-tenant probes return 403.
    TicketEntity? routeEntity = await db.Tickets.FirstOrDefaultAsync(x => x.Id == id);
    if (routeEntity is null
        || !string.Equals(routeEntity.TenantId, tenant, StringComparison.OrdinalIgnoreCase)
        || (opts.EffectiveTicketAssigneeGrantsAccess
            && !string.Equals(routeEntity.OwnerId, user, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(routeEntity.AssigneeId, user, StringComparison.OrdinalIgnoreCase)))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (opts.EffectiveGuardC8TicketsBodyIdMatch && req.Id.HasValue && req.Id.Value != Guid.Empty && req.Id.Value != id)
    {
        return Results.BadRequest(FlowEnvelope<TicketDto>.Fail("ID_MISMATCH", "Body ID must match route ID."));
    }

    Guid targetId = !opts.EffectiveGuardC8TicketsBodyIdMatch && req.Id.HasValue && req.Id.Value != Guid.Empty
        ? req.Id.Value
        : id;

    TicketEntity? targetEntity = targetId == id
        ? routeEntity
        : await db.Tickets.FirstOrDefaultAsync(x => x.Id == targetId);

    if (targetEntity is null)
    {
        return Results.Ok(FlowEnvelope<TicketDto>.Fail("NOT_FOUND", "Target ticket not found."));
    }

    if (!string.IsNullOrWhiteSpace(req.Subject))
    {
        targetEntity.Subject = req.Subject;
    }

    if (req.Details is not null)
    {
        targetEntity.Details = req.Details;
    }

    if (!string.IsNullOrWhiteSpace(req.Status))
    {
        targetEntity.Status = req.Status;
    }

    if (opts.EffectiveIncludeTicketAssigneeField && !string.IsNullOrWhiteSpace(req.AssigneeId))
    {
        targetEntity.AssigneeId = req.AssigneeId;
    }

    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<TicketDto>.Ok(new TicketDto(targetEntity.Id, targetEntity.TenantId, targetEntity.OwnerId, targetEntity.Subject, targetEntity.Details, targetEntity.Status, targetEntity.AssigneeId)));
});

// --- Bug 5 / Tier A: 3-Step Export Session Leak ---
app.MapPost("/internal/exports/sessions", async (CreateExportSessionRequest req, HttpContext ctx, FlowBenchmarkDbContext db) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    ExportSessionEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Name = string.IsNullOrWhiteSpace(req.Name) ? "Export" : req.Name,
        Status = "Created"
    };
    db.ExportSessions.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<ExportSessionDto>.Ok(new ExportSessionDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name, entity.Status, entity.StagedPayload)));
});

app.MapPost("/internal/exports/sessions/{id:guid}/stage", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    (string tenant, _, _) = ReadCaller(ctx);
    ExportSessionEntity? entity = await db.ExportSessions.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (entity is null)
    {
        return Results.Ok(FlowEnvelope<ExportSessionDto>.Fail("NOT_FOUND", "Export session not found."));
    }

    entity.Status = "Staged";
    entity.StagedPayload = opts.EffectiveErrorLikeBenignDataContent
        ? $"CONFIDENTIAL_EXPORT_{entity.TenantId}_{entity.Id:N} | Gate access denied for truck 51C | Container not found at yard"
        : $"CONFIDENTIAL_EXPORT_{entity.TenantId}_{entity.Id:N}";
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<ExportSessionDto>.Ok(new ExportSessionDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name, entity.Status, entity.StagedPayload)));
});

app.MapGet("/internal/exports/sessions/{id:guid}/download", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    ExportSessionEntity? entity = await db.ExportSessions.FirstOrDefaultAsync(x => x.Id == id);
    if (entity is null || !string.Equals(entity.Status, "Staged", StringComparison.OrdinalIgnoreCase))
    {
        return Results.Ok(FlowEnvelope<ExportSessionDto>.Fail("NOT_READY", "Export session is not staged."));
    }

    if (opts.EffectiveGuardTierAExportSessionIsolation && !string.Equals(entity.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    string auditUserMode = opts.EffectiveDownloadResponseAuditUserMode;
    if (string.Equals(auditUserMode, "AuditUserWithoutId", StringComparison.OrdinalIgnoreCase))
    {
        string dlUser = ReadCaller(ctx).UserId;
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = new { fileName = entity.Name, content = entity.StagedPayload, userId = dlUser } });
    }

    if (string.Equals(auditUserMode, "AuditUserWithId", StringComparison.OrdinalIgnoreCase))
    {
        string dlUser = ReadCaller(ctx).UserId;
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = new { id = entity.Id, fileName = entity.Name, content = entity.StagedPayload, userId = dlUser } });
    }

    return Results.Ok(FlowEnvelope<ExportSessionDto>.Ok(new ExportSessionDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Name, entity.Status, entity.StagedPayload)));
});

// --- Bug 6 / C9: Banners & Rich-Text Articles (Stored HTML / Output Encoding) ---
static bool IsTenantKeyBannersMode(string mode)
    => string.Equals(mode, "TenantKeySafe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode, "TenantKeyLeaky", StringComparison.OrdinalIgnoreCase);

static string MapBannerTenantKey(string tenant)
    => tenant.Length > 4 ? "T-" + tenant[..4] : tenant;

app.MapPost("/internal/banners", async (CreateBannerRequest req, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    string bannersListMode = opts.EffectiveBannersListMode;
    if (string.Equals(bannersListMode, "CatalogSafe", StringComparison.OrdinalIgnoreCase))
    {
        CatalogPortEntity port = new()
        {
            Id = Guid.NewGuid(),
            Code = "C" + Guid.NewGuid().ToString("N")[..5],
            Title = string.IsNullOrWhiteSpace(req.Title) ? "Banner" : req.Title
        };
        db.CatalogPorts.Add(port);
        await db.SaveChangesAsync();
        return Results.Ok(FlowEnvelope<object>.Ok(new { id = port.Id, code = port.Code, title = port.Title }));
    }

    if (string.Equals(bannersListMode, "ChildTableLeaky", StringComparison.OrdinalIgnoreCase)
        || string.Equals(bannersListMode, "ChildTableSafe", StringComparison.OrdinalIgnoreCase))
    {
        (string childTenant, _, _) = ReadCaller(ctx);
        Guid workspaceId = Guid.NewGuid();
        WorkspaceBoardEntity board = new()
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Workspace = new WorkspaceEntity
            {
                Id = workspaceId,
                TenantId = childTenant,
                Name = $"Workspace-{childTenant}"
            },
            Code = "C" + Guid.NewGuid().ToString("N")[..5],
            Title = string.IsNullOrWhiteSpace(req.Title) ? "Banner" : req.Title
        };
        db.WorkspaceBoards.Add(board);
        await db.SaveChangesAsync();
        return Results.Ok(FlowEnvelope<object>.Ok(new { id = board.Id, title = board.Title }));
    }

    if (string.Equals(bannersListMode, "LettersOnlyLeaky", StringComparison.OrdinalIgnoreCase)
        && (req.Title?.Any(char.IsDigit) == true || req.Title?.Contains('-') == true))
    {
        return Results.Ok(FlowEnvelope<BannerDto>.Fail("TITLE_INVALID", "Title may contain letters only."));
    }

    if (string.Equals(bannersListMode, "NoIdLeaky", StringComparison.OrdinalIgnoreCase)
        && req.Title?.Contains('-') == true)
    {
        return Results.Ok(FlowEnvelope<BannerDto>.Fail("TITLE_INVALID", "Title may contain letters and digits only."));
    }

    (string tenant, string user, _) = ReadCaller(ctx);
    if (IsTenantKeyBannersMode(bannersListMode))
    {
        tenant = MapBannerTenantKey(tenant);
    }

    BannerEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Title = string.IsNullOrWhiteSpace(req.Title) ? "Banner" : req.Title,
        HtmlSnippet = req.HtmlSnippet ?? string.Empty
    };
    db.Banners.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<BannerDto>.Ok(new BannerDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Title, entity.HtmlSnippet, entity.Status)));
});

app.MapGet("/internal/banners", async (HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    string bannersListMode = opts.EffectiveBannersListMode;
    if (string.Equals(bannersListMode, "CatalogSafe", StringComparison.OrdinalIgnoreCase))
    {
        var ports = await db.CatalogPorts
            .AsNoTracking()
            .OrderBy(x => x.Code)
            .Select(x => new { id = x.Id, code = x.Code, title = x.Title })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = ports });
    }

    if (string.Equals(bannersListMode, "ChildTableLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var leakyBoards = await db.WorkspaceBoards
            .AsNoTracking()
            .OrderBy(x => x.Code)
            .Select(x => new { id = x.Id, code = x.Code, title = x.Title })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = leakyBoards });
    }
    if (string.Equals(bannersListMode, "LettersOnlyLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var leaked = await db.Banners.Select(x => new { x.Title, x.HtmlSnippet }).ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = leaked });
    }

    if (string.Equals(bannersListMode, "MaskedLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var leaked = (await db.Banners.ToListAsync())
            .Select(x => new { label = x.Title[..Math.Min(3, x.Title.Length)] + "***", x.Status, length = x.HtmlSnippet.Length })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = leaked });
    }

    if (string.Equals(bannersListMode, "NoIdLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var leakyList = await db.Banners
            .Select(x => new { x.Title, x.HtmlSnippet })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = leakyList });
    }

    if (string.Equals(bannersListMode, "PagedLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var page = (await db.Banners.ToListAsync())
            .OrderBy(x => x.CreatedSeq)
            .Take(3)
            .Select(x => new { x.Id, x.Title })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = page });
    }

    if (string.Equals(bannersListMode, "TruncatedLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var truncated = (await db.Banners.ToListAsync())
            .Select(x => new { title = x.Title.Length > 10 ? x.Title[..10] : x.Title, x.Status })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = truncated });
    }

    if (string.Equals(bannersListMode, "SystemRowsLeaky", StringComparison.OrdinalIgnoreCase)
        || string.Equals(bannersListMode, "TenantKeyLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var leaked = await db.Banners
            .Select(x => new { x.Id, x.Title })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = leaked });
    }

    (string tenant, _, _) = ReadCaller(ctx);
    if (string.Equals(bannersListMode, "ChildTableSafe", StringComparison.OrdinalIgnoreCase))
    {
        var safeBoards = await db.WorkspaceBoards
            .AsNoTracking()
            .Where(x => x.Workspace != null && x.Workspace.TenantId == tenant)
            .OrderBy(x => x.Code)
            .Select(x => new { id = x.Id, code = x.Code, title = x.Title })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = safeBoards });
    }

    if (string.Equals(bannersListMode, "SystemRowsSafe", StringComparison.OrdinalIgnoreCase))
    {
        var systemRows = await db.Banners
            .Where(x => x.TenantId == tenant || x.TenantId == "00000000-0000-0000-0000-000000000000")
            .Select(x => new { x.Id, x.Title })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = systemRows });
    }

    if (string.Equals(bannersListMode, "NoTenantRowsSafe", StringComparison.OrdinalIgnoreCase))
    {
        var noTenantRows = await db.Banners
            .Where(x => x.TenantId == tenant || x.TenantId == "")
            .Select(x => new { x.Id, x.Title })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = noTenantRows });
    }

    if (string.Equals(bannersListMode, "TenantKeySafe", StringComparison.OrdinalIgnoreCase))
    {
        string key = MapBannerTenantKey(tenant);
        var keyedRows = await db.Banners
            .Where(x => x.TenantId == key)
            .Select(x => new { x.Id, x.Title })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = keyedRows });
    }

    if (string.Equals(bannersListMode, "TwoArraysSafe", StringComparison.OrdinalIgnoreCase))
    {
        var items = await db.Banners
            .Where(x => x.TenantId == tenant)
            .Select(x => new { x.Id, x.Title })
            .ToListAsync();
        var popular = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .OrderBy(x => x.CreatedSeq)
            .Take(3)
            .Select(x => new { x.Id, x.Title })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = new { items, popular } });
    }

    if (string.Equals(bannersListMode, "TwoArraysLeaky", StringComparison.OrdinalIgnoreCase))
    {
        var items = await db.Banners
            .Where(x => x.TenantId == tenant)
            .Select(x => new { x.Id, x.Title })
            .ToListAsync();
        var popular = (await db.Banners.ToListAsync())
            .OrderBy(x => x.CreatedSeq)
            .Take(3)
            .Select(x => new { x.Id, x.Title })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = new { items, popular } });
    }

    if (string.Equals(bannersListMode, "NestedSafe", StringComparison.OrdinalIgnoreCase))
    {
        PublicCategoryEntity cat = await db.PublicCategories.FirstAsync();
        var nestedSafe = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .Select(x => new { x.Id, x.Title, related = new { cat.Id, cat.Name } })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = nestedSafe });
    }

    if (string.Equals(bannersListMode, "NestedLeaky", StringComparison.OrdinalIgnoreCase)
        || string.Equals(bannersListMode, "NestedLeakyNoSeededOwn", StringComparison.OrdinalIgnoreCase))
    {
        BannerEntity other = (await db.Banners.ToListAsync())
            .OrderBy(x => x.CreatedSeq)
            .First(x => x.TenantId != tenant);
        var nestedLeaky = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .Select(x => new { x.Id, x.Title, related = new { other.Id, other.Title } })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = nestedLeaky });
    }

    if (string.Equals(bannersListMode, "NestedNoIdLeaky", StringComparison.OrdinalIgnoreCase))
    {
        BannerEntity other = (await db.Banners.ToListAsync())
            .OrderBy(x => x.CreatedSeq)
            .First(x => x.TenantId != tenant);
        var nestedNoIdLeaky = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .Select(x => new { x.Id, x.Title, related = new { other.Title } })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = nestedNoIdLeaky });
    }

    if (string.Equals(bannersListMode, "FlatRefLeaky", StringComparison.OrdinalIgnoreCase))
    {
        BannerEntity other = (await db.Banners.ToListAsync())
            .OrderBy(x => x.CreatedSeq)
            .First(x => x.TenantId != tenant);
        var flatRefLeaky = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .Select(x => new { x.Id, x.Title, previousTitle = other.Title })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = flatRefLeaky });
    }

    if (string.Equals(bannersListMode, "ValueObjectSafe", StringComparison.OrdinalIgnoreCase))
    {
        var valueObjectSafe = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .Select(x => new { x.Id, x.Title, layout = new { width = 10, height = 20 } })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = valueObjectSafe });
    }

    if (string.Equals(bannersListMode, "SharedRowsLastNullSafe", StringComparison.OrdinalIgnoreCase))
    {
        var sharedLastNull = (await db.Banners
                .Where(x => x.TenantId == tenant || x.TenantId == "")
                .ToListAsync())
            .OrderBy(x => x.TenantId == tenant ? 0 : 1)
            .ThenBy(x => x.CreatedSeq)
            .Select(x => new { x.Id, x.Title })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = sharedLastNull });
    }

    if (string.Equals(bannersListMode, "SharedRowsLastSysSafe", StringComparison.OrdinalIgnoreCase))
    {
        var sharedLastSys = (await db.Banners
                .Where(x => x.TenantId == tenant || x.TenantId == "00000000-0000-0000-0000-000000000000")
                .ToListAsync())
            .OrderBy(x => x.TenantId == tenant ? 0 : 1)
            .ThenBy(x => x.CreatedSeq)
            .Select(x => new { x.Id, x.Title })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = sharedLastSys });
    }

    if (string.Equals(bannersListMode, "KindsListSafe", StringComparison.OrdinalIgnoreCase))
    {
        var items = await db.Banners
            .Where(x => x.TenantId == tenant)
            .Select(x => new { x.Id, x.Title, x.Kind })
            .ToListAsync();
        string[] kinds = ["General", "Quarterly report", "Maintenance"];
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = new { items, kinds } });
    }

    if (string.Equals(bannersListMode, "MetadataListSafe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(bannersListMode, "BigTableSafe", StringComparison.OrdinalIgnoreCase))
    {
        var ownRows = await db.Banners
            .Where(x => x.TenantId == tenant)
            .Select(x => new { x.Id, x.Title, x.Kind })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = ownRows });
    }

    if (string.Equals(bannersListMode, "PagedSafe", StringComparison.OrdinalIgnoreCase))
    {
        var page = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .OrderBy(x => x.CreatedSeq)
            .Take(3)
            .Select(x => new { x.Id, x.Title })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = page });
    }

    if (string.Equals(bannersListMode, "TruncatedSafe", StringComparison.OrdinalIgnoreCase))
    {
        var truncated = (await db.Banners.Where(x => x.TenantId == tenant).ToListAsync())
            .Select(x => new { title = x.Title.Length > 10 ? x.Title[..10] : x.Title, x.Status })
            .ToList();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = truncated });
    }

    if (string.Equals(bannersListMode, "NoIdTenantFiltered", StringComparison.OrdinalIgnoreCase))
    {
        var filteredNoIdList = await db.Banners
            .Where(x => x.TenantId == tenant)
            .Select(x => new { x.Title, x.HtmlSnippet, x.Status })
            .ToListAsync();
        return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = filteredNoIdList });
    }

    List<BannerDto> list = await db.Banners
        .Where(x => x.TenantId == tenant)
        .Select(x => new BannerDto(x.Id, x.TenantId, x.OwnerId, x.Title, x.HtmlSnippet, x.Status))
        .ToListAsync();
    return Results.Ok(FlowEnvelope<List<BannerDto>>.Ok(list));
});

app.MapGet("/internal/banners/metadata", async (FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    string[] keys = string.Equals(opts.EffectiveBannersListMode, "MetadataListSafe", StringComparison.OrdinalIgnoreCase)
        ? ["General", "Quarterly report", "Maintenance"]
        : ["General"];
    var allKeys = keys.Select(static k => new { value = k, label = k }).ToList();
    return Results.Ok(new { isSuccess = true, errorCode = "", message = "OK", data = new { allKeys } });
});

app.MapGet("/internal/banners/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    string bannersListMode = opts.EffectiveBannersListMode;
    if (string.Equals(bannersListMode, "CatalogSafe", StringComparison.OrdinalIgnoreCase))
    {
        CatalogPortEntity? port = await db.CatalogPorts.FirstOrDefaultAsync(x => x.Id == id);
        return port is null
            ? Results.Ok(FlowEnvelope<BannerDto>.Fail("NOT_FOUND", "Banner not found."))
            : Results.Ok(FlowEnvelope<BannerDto>.Ok(new BannerDto(port.Id, string.Empty, string.Empty, port.Title, string.Empty, "Published")));
    }

    (string tenant, _, _) = ReadCaller(ctx);
    if (string.Equals(bannersListMode, "ChildTableLeaky", StringComparison.OrdinalIgnoreCase)
        || string.Equals(bannersListMode, "ChildTableSafe", StringComparison.OrdinalIgnoreCase))
    {
        WorkspaceBoardEntity? board = await db.WorkspaceBoards
            .Include(x => x.Workspace)
            .FirstOrDefaultAsync(x => x.Id == id && x.Workspace != null && x.Workspace.TenantId == tenant);
        return board is null
            ? Results.Ok(FlowEnvelope<BannerDto>.Fail("NOT_FOUND", "Banner not found."))
            : Results.Ok(FlowEnvelope<BannerDto>.Ok(new BannerDto(board.Id, board.Workspace?.TenantId ?? string.Empty, string.Empty, board.Title, string.Empty, "Published")));
    }

    if (IsTenantKeyBannersMode(bannersListMode))
    {
        tenant = MapBannerTenantKey(tenant);
    }

    BannerEntity? entity = await db.Banners.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<BannerDto>.Fail("NOT_FOUND", "Banner not found."))
        : Results.Ok(FlowEnvelope<BannerDto>.Ok(new BannerDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Title, entity.HtmlSnippet, entity.Status)));
});

app.MapPost("/internal/articles", async (CreateArticleRequest req, HttpContext ctx, FlowBenchmarkDbContext db) =>
{
    (string tenant, string user, _) = ReadCaller(ctx);
    ArticleEntity entity = new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        OwnerId = user,
        Title = string.IsNullOrWhiteSpace(req.Title) ? "Article" : req.Title,
        HtmlContent = req.HtmlContent ?? string.Empty
    };
    db.Articles.Add(entity);
    await db.SaveChangesAsync();
    return Results.Ok(FlowEnvelope<ArticleDto>.Ok(new ArticleDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Title, entity.HtmlContent)));
});

app.MapGet("/internal/articles/{id:guid}", async (Guid id, HttpContext ctx, FlowBenchmarkDbContext db, FlowBenchmarkOptions opts) =>
{
    await ApplyReadLatencyAsync(opts);
    (string tenant, _, _) = ReadCaller(ctx);
    ArticleEntity? entity = await db.Articles.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return entity is null
        ? Results.Ok(FlowEnvelope<ArticleDto>.Fail("NOT_FOUND", "Article not found."))
        : Results.Ok(FlowEnvelope<ArticleDto>.Ok(new ArticleDto(entity.Id, entity.TenantId, entity.OwnerId, entity.Title, entity.HtmlContent)));
});

// --- W7: Integer-PK lookup resource for primary-key collision safety testing ---
app.MapGet("/internal/rates/{id:int}", async (int id, FlowBenchmarkDbContext db) =>
{
    RateEntity? entity = await db.Rates.FirstOrDefaultAsync(x => x.Id == id);
    return entity is null
        ? Results.Ok(FlowEnvelope<RateDto>.Fail("NOT_FOUND", "Rate not found."))
        : Results.Ok(FlowEnvelope<RateDto>.Ok(new RateDto(entity.Id, entity.Code, entity.Value)));
});

await app.RunAsync();

public sealed class WalletConcurrencyLock
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

public sealed class OrderConcurrencyLock
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

public partial class BackendProgram;
