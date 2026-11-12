namespace Muonroi.RuleGen.Commands;

/// <summary>
/// RuleGen CLI command: <c>security-audit</c>.
/// Audits a serialized <see cref="MApiSecurityGraph"/> JSON or offline compiled assembly against
/// OSS static security policies (<c>MSEC001</c>–<c>MSEC004</c>), applies <see cref="SecurityBaselineStore"/>
/// ratchets, writes SARIF v2.1.0 or JSON reports, and optionally invokes <see cref="IRuleProliferationBrain"/>
/// to proliferate multi-step security and abuse <see cref="NeuronScenario"/>s.
/// </summary>
internal static class SecurityAuditCommand
{
    private static readonly JsonSerializerOptions GraphReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions ReportWriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static Task<int> RunAsync(CommandContext context)
        => RunAsync(context, brainOverride: null, CancellationToken.None);

    public static async Task<int> RunAsync(
        CommandContext context,
        IRuleProliferationBrain? brainOverride,
        CancellationToken cancellationToken = default)
    {
        string? graphFile = OptionReader.GetString(context, "graph-file");
        string? assemblyFile = OptionReader.GetString(context, "assembly");
        string? baselineFile = OptionReader.GetString(context, "baseline-file");
        string output = OptionReader.GetString(context, "output") ?? "security-audit.sarif.json";
        string format = (OptionReader.GetString(context, "format") ?? "sarif").Trim();
        bool failOnFindings = OptionReader.GetBool(context, "fail-on-findings", true);
        bool proliferate = OptionReader.GetBool(context, "proliferate", false);
        int maxScenarios = int.TryParse(OptionReader.GetString(context, "max-scenarios"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax) && parsedMax > 0
            ? parsedMax
            : 20;
        string? scenariosOutputOverride = OptionReader.GetString(context, "scenarios-output");
        string? brainProviderOverride = OptionReader.GetString(context, "brain-provider");

        if (string.IsNullOrWhiteSpace(graphFile) && string.IsNullOrWhiteSpace(assemblyFile))
        {
            CommandLineWriter.WriteError("Either --graph-file <path.json> or --assembly <path.dll> is required.");
            return 1;
        }

        if (!string.Equals(format, "sarif", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            CommandLineWriter.WriteError($"Unsupported --format '{format}'. Supported values are 'sarif' or 'json'.");
            return 1;
        }

        MApiSecurityGraph? graph = await LoadOrBuildSecurityGraphAsync(
            context.WorkingDirectory,
            graphFile,
            assemblyFile,
            cancellationToken);
        if (graph is null)
        {
            return 1;
        }

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        if (!string.IsNullOrWhiteSpace(baselineFile))
        {
            string baselinePath = Path.GetFullPath(baselineFile, context.WorkingDirectory);
            if (!File.Exists(baselinePath))
            {
                CommandLineWriter.WriteError($"Security baseline file not found: {baselinePath}");
                return 1;
            }

            SecurityBaselineStore baselineStore = new();
            try
            {
                SecurityBaselineDocument baselineDoc = await baselineStore.LoadAsync(baselinePath, cancellationToken);
                baselineStore.ApplyBaseline(findings, baselineDoc);
            }
            catch (Exception ex)
            {
                CommandLineWriter.WriteError($"Invalid security baseline: {ex.Message}");
                return 1;
            }
        }

        MSecurityAuditReport report = new()
        {
            Graph = graph,
            Findings = findings,
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = graph.Endpoints.Count,
                StaticAuditedEndpoints = graph.Endpoints.Count
            }
        };

        string outputPath = Path.GetFullPath(output, context.WorkingDirectory);
        string? outputDirectory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        if (string.Equals(format, "sarif", StringComparison.OrdinalIgnoreCase))
        {
            SarifReportWriter sarifWriter = new();
            await sarifWriter.WriteToFileAsync(report, outputPath, cancellationToken);
        }
        else
        {
            string reportJson = JsonSerializer.Serialize(report, ReportWriteJsonOptions);
            await File.WriteAllTextAsync(outputPath, reportJson, Encoding.UTF8, cancellationToken);
        }

        CommandLineWriter.WriteSuccess($"Security audit report ({format.ToUpperInvariant()}) written -> {outputPath}");

        if (proliferate)
        {
            string scenariosPath = ResolveScenariosOutputPath(outputPath, scenariosOutputOverride, context.WorkingDirectory);
            await RunSecurityProliferationAsync(
                graph,
                findings,
                maxScenarios,
                scenariosPath,
                brainOverride,
                brainProviderOverride,
                cancellationToken);
        }

        int unsuppressedCount = findings.Count(static f => !f.IsSuppressedByBaseline);
        int suppressedCount = findings.Count - unsuppressedCount;
        PrintAuditSummary(graph, findings.Count, unsuppressedCount, suppressedCount);

        if (report.HasBlockingFailures && failOnFindings)
        {
            CommandLineWriter.WriteError(
                $"Security gate failed: {unsuppressedCount} unsuppressed finding(s) detected.");
            return 2;
        }

        return 0;
    }

    internal static string BuildEndpointSecurityRuleSetJson(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyList<MSecurityFinding> endpointFindings)
    {
        string workflowName = BuildEndpointSeedCode(endpoint);
        List<Dictionary<string, object?>> inputColumns = [];
        HashSet<string> addedFields = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (!addedFields.Add(param.Name))
            {
                continue;
            }

            inputColumns.Add(new Dictionary<string, object?>
            {
                ["name"] = param.Name,
                ["dataType"] = MapClrTypeToProliferationDataType(param.TypeName),
                ["isRequired"] = !param.IsOptional,
                ["description"] = $"HTTP {param.Source} parameter ({param.TypeName}); pagination={param.IsPaginationParameter}; sensitive={param.IsSensitive}"
            });
        }

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (!addedFields.Add(field.FieldPath))
            {
                continue;
            }

            List<string> constraints = [];
            if (field.MinLength.HasValue) constraints.Add($"minLen={field.MinLength.Value}");
            if (field.MaxLength.HasValue) constraints.Add($"maxLen={field.MaxLength.Value}");
            if (field.GreaterThan.HasValue) constraints.Add($">{field.GreaterThan.Value}");
            if (field.GreaterThanOrEqual.HasValue) constraints.Add($">={field.GreaterThanOrEqual.Value}");
            if (field.LessThan.HasValue) constraints.Add($"<{field.LessThan.Value}");
            if (field.LessThanOrEqual.HasValue) constraints.Add($"<={field.LessThanOrEqual.Value}");
            if (!string.IsNullOrWhiteSpace(field.RegexPattern)) constraints.Add($"regex={field.RegexPattern}");
            if (field.IsEmail) constraints.Add("email=true");
            if (field.IsSensitive) constraints.Add("sensitive=true");

            inputColumns.Add(new Dictionary<string, object?>
            {
                ["name"] = field.FieldPath,
                ["dataType"] = MapClrTypeToProliferationDataType(field.TypeName),
                ["isRequired"] = field.IsNotNull || field.IsNotEmpty,
                ["description"] = $"DTO validation field ({field.TypeName}): {string.Join(", ", constraints)}"
            });
        }

        MEndpointAuthMetadata auth = endpoint.EndpointAuth;
        if (!auth.HasPublicEndpointAttribute)
        {
            if (addedFields.Add("__auth_persona"))
            {
                string rolesDesc = auth.Roles.Count > 0 ? string.Join(",", auth.Roles) : "authenticated";
                inputColumns.Add(new Dictionary<string, object?>
                {
                    ["name"] = "__auth_persona",
                    ["dataType"] = "string",
                    ["isRequired"] = true,
                    ["description"] = $"Authentication/RBAC persona token (roles={rolesDesc}, hasAuthorize={auth.HasAuthorizeAttribute})"
                });
            }

            IReadOnlyList<string> effectivePermissions =
            [
                .. auth.Permissions.Select(static p => p.PermissionName),
                .. (endpoint.Mediator?.Permissions ?? [])
            ];

            if (effectivePermissions.Count > 0 && addedFields.Add("__permission_grant"))
            {
                inputColumns.Add(new Dictionary<string, object?>
                {
                    ["name"] = "__permission_grant",
                    ["dataType"] = "string",
                    ["isRequired"] = true,
                    ["description"] = $"Required BFLA permission grants: {string.Join(", ", effectivePermissions)}"
                });
            }

            if ((auth.RequiresTenantIsolation || endpoint.Mediator?.ImplementsTenantRequest == true) &&
                addedFields.Add("__tenant_id"))
            {
                inputColumns.Add(new Dictionary<string, object?>
                {
                    ["name"] = "__tenant_id",
                    ["dataType"] = "string",
                    ["isRequired"] = true,
                    ["description"] = "Cross-tenant BOLA isolation boundary identifier"
                });
            }

            if (auth.IsOwnerScoped && addedFields.Add("__owner_user_id"))
            {
                inputColumns.Add(new Dictionary<string, object?>
                {
                    ["name"] = "__owner_user_id",
                    ["dataType"] = "string",
                    ["isRequired"] = true,
                    ["description"] = $"Intra-tenant BOLA owner check on {auth.OwnerPropertyName ?? "CreatorUserId"} via route param {auth.OwnerRouteParameterName ?? "id"}"
                });
            }
        }

        if (endpoint.RuleEngineAndSinks is { NumericThresholds.Count: > 0 } ruleSummary &&
            addedFields.Add("__rule_threshold_probe"))
        {
            inputColumns.Add(new Dictionary<string, object?>
            {
                ["name"] = "__rule_threshold_probe",
                ["dataType"] = "decimal",
                ["isRequired"] = false,
                ["description"] = $"RuleFlow numeric thresholds: {string.Join(", ", ruleSummary.NumericThresholds)}"
            });
        }

        List<Dictionary<string, object?>> outputColumns =
        [
            new()
            {
                ["name"] = "expectedHttpStatus",
                ["dataType"] = "int"
            },
            new()
            {
                ["name"] = "securityAssertion",
                ["dataType"] = "string"
            }
        ];

        var payload = new
        {
            workflowName,
            hitPolicy = "COLLECT",
            inputColumns,
            outputColumns,
            securityContract = new
            {
                endpointId = endpoint.EndpointId,
                httpMethod = endpoint.Transport.HttpMethod,
                routeTemplate = endpoint.Transport.RouteTemplate,
                bindsEntityDirectly = endpoint.Transport.BindsEntityDirectly,
                exposesSensitiveEntityDirectly = endpoint.Transport.ExposesSensitiveEntityDirectly,
                endpointAuth = endpoint.EndpointAuth,
                mediator = endpoint.Mediator,
                validationBoundaries = endpoint.ValidationAndStorage,
                ruleFlows = endpoint.RuleEngineAndSinks,
                staticFindings = endpointFindings.Select(static f => new
                {
                    f.RuleId,
                    severity = f.Severity.ToString(),
                    f.Message
                }).ToArray()
            }
        };

        return JsonSerializer.Serialize(payload, ReportWriteJsonOptions);
    }

    internal static string ResolveScenariosOutputPath(
        string mainOutputPath,
        string? explicitScenariosOutput,
        string workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitScenariosOutput))
        {
            return Path.GetFullPath(explicitScenariosOutput, workingDirectory);
        }

        if (mainOutputPath.EndsWith(".sarif.json", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat(mainOutputPath.AsSpan(0, mainOutputPath.Length - ".sarif.json".Length), ".scenarios.json");
        }

        return Path.ChangeExtension(mainOutputPath, ".scenarios.json");
    }

    private static async Task<MApiSecurityGraph?> LoadOrBuildSecurityGraphAsync(
        string workingDirectory,
        string? graphFile,
        string? assemblyFile,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(graphFile))
        {
            string graphPath = Path.GetFullPath(graphFile, workingDirectory);
            if (!File.Exists(graphPath))
            {
                CommandLineWriter.WriteError($"Security graph file not found: {graphPath}");
                return null;
            }

            try
            {
                string rawJson = await File.ReadAllTextAsync(graphPath, Encoding.UTF8, cancellationToken);
                MApiSecurityGraph? parsed = JsonSerializer.Deserialize<MApiSecurityGraph>(rawJson, GraphReadJsonOptions);
                if (parsed is null)
                {
                    CommandLineWriter.WriteError($"Security graph file deserialized to null: {graphPath}");
                    return null;
                }

                return parsed;
            }
            catch (Exception ex)
            {
                CommandLineWriter.WriteError($"Failed to parse security graph file '{graphPath}': {ex.Message}");
                return null;
            }
        }

        string resolvedAssemblyPath = Path.GetFullPath(assemblyFile ?? string.Empty, workingDirectory);
        if (!File.Exists(resolvedAssemblyPath))
        {
            CommandLineWriter.WriteError($"Assembly file not found: {resolvedAssemblyPath}");
            return null;
        }

        try
        {
            return OfflineAssemblySecurityGraphBuilder.BuildFromAssembly(resolvedAssemblyPath);
        }
        catch (Exception ex)
        {
            CommandLineWriter.WriteError($"Failed to extract security graph from assembly '{resolvedAssemblyPath}': {ex.Message}");
            return null;
        }
    }

    private static async Task RunSecurityProliferationAsync(
        MApiSecurityGraph graph,
        IReadOnlyList<MSecurityFinding> findings,
        int maxScenarios,
        string scenariosOutputPath,
        IRuleProliferationBrain? brainOverride,
        string? brainProviderOverride,
        CancellationToken cancellationToken)
    {
        ServiceProvider? disposableProvider = null;
        IProliferationStore? store = null;
        IRuleProliferationBrain brain;

        try
        {
            if (brainOverride is not null)
            {
                brain = brainOverride;
            }
            else
            {
                IConfiguration configuration = new ConfigurationBuilder()
                    .AddEnvironmentVariables("MUONROI_")
                    .Build();

                string effectiveProvider = brainProviderOverride
                    ?? configuration["Proliferation:BrainProvider"]
                    ?? "ollama";

                if (string.Equals(effectiveProvider, "synthetic", StringComparison.OrdinalIgnoreCase))
                {
                    brain = new SyntheticSecurityProliferationBrain(new SyntheticScenarioGenerator());
                }
                else
                {
                    ServiceCollection services = new();
                    services.AddMProliferationEngine(configuration);
                    if (!string.IsNullOrWhiteSpace(brainProviderOverride))
                    {
                        ProliferationOptions opts = new();
                        configuration.GetSection(ProliferationOptions.SectionName).Bind(opts);
                        opts.BrainProvider = brainProviderOverride;
                        services.AddSingleton(opts);
                    }

                    disposableProvider = services.BuildServiceProvider();
                    brain = disposableProvider.GetRequiredService<IRuleProliferationBrain>();
                    store = disposableProvider.GetService<IProliferationStore>();
                }
            }

            List<NeuronScenario> allScenarios = [];
            HashSet<string> modelsUsed = new(StringComparer.OrdinalIgnoreCase);
            int endpointCount = graph.Endpoints.Count;
            int remainingBudget = maxScenarios;

            for (int index = 0; index < endpointCount && remainingBudget > 0; index++)
            {
                MApiSecurityEndpointNode endpoint = graph.Endpoints[index];
                int endpointsLeft = endpointCount - index;
                int endpointBudget = Math.Max(1, (int)Math.Ceiling((double)remainingBudget / endpointsLeft));

                IReadOnlyList<MSecurityFinding> endpointFindings = findings
                    .Where(f => string.Equals(f.EndpointId, endpoint.EndpointId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();

                string seedCode = BuildEndpointSeedCode(endpoint);
                string ruleSetJson = BuildEndpointSecurityRuleSetJson(endpoint, endpointFindings);
                RuleSetKind kind = RuleSetKindDetector.Detect(ruleSetJson);

                ProliferationContext prolifContext = new()
                {
                    Scope = ProliferationScope.Workflow,
                    CurrentDepth = 0,
                    RemainingBudget = endpointBudget,
                    FocusAreas = BuildEndpointFocusAreas(endpoint),
                    TenantId = null,
                    RuleSetKind = kind
                };

                ProliferationPlan plan = await brain.AnalyzeAsync(
                    seedRuleCode: seedCode,
                    ruleSetJson: ruleSetJson,
                    executionResult: null,
                    factBagSnapshot: null,
                    context: prolifContext,
                    ct: cancellationToken);

                if (!string.IsNullOrWhiteSpace(plan.AiModelUsed))
                {
                    modelsUsed.Add(plan.AiModelUsed);
                }

                IReadOnlyList<NeuronScenario> selected = plan.Scenarios.Count > remainingBudget
                    ? [.. plan.Scenarios.Take(remainingBudget)]
                    : plan.Scenarios;

                if (selected.Count > 0 && store is not null)
                {
                    await store.SaveScenariosAsync(selected, cancellationToken);
                }

                allScenarios.AddRange(selected);
                remainingBudget -= selected.Count;
            }

            string? scenariosDir = Path.GetDirectoryName(scenariosOutputPath);
            if (!string.IsNullOrWhiteSpace(scenariosDir))
            {
                Directory.CreateDirectory(scenariosDir);
            }

            var exportDocument = new
            {
                applicationName = graph.ApplicationName,
                generatedAtUtc = DateTimeOffset.UtcNow,
                endpointsProliferated = endpointCount,
                totalScenarios = allScenarios.Count,
                aiModelsUsed = modelsUsed.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                scenarios = allScenarios
            };

            string scenariosJson = JsonSerializer.Serialize(exportDocument, ReportWriteJsonOptions);
            await File.WriteAllTextAsync(scenariosOutputPath, scenariosJson, Encoding.UTF8, cancellationToken);

            CommandLineWriter.WriteSuccess(
                $"Proliferated {allScenarios.Count} security/abuse scenario(s) across {endpointCount} endpoint(s) -> {scenariosOutputPath}");
        }
        finally
        {
            if (disposableProvider is not null)
            {
                await disposableProvider.DisposeAsync();
            }
        }
    }

    private static IReadOnlyList<string> BuildEndpointFocusAreas(MApiSecurityEndpointNode endpoint)
    {
        List<string> areas = ["multi-step-security-abuse", "validation-boundary"];

        if (!endpoint.EndpointAuth.HasPublicEndpointAttribute)
        {
            areas.Add("broken-authentication");
            if (endpoint.EndpointAuth.Permissions.Count > 0 || endpoint.EndpointAuth.Roles.Count > 0 || endpoint.Mediator?.HasMAuthorize == true)
            {
                areas.Add("bfla-privilege-escalation");
            }

            if (endpoint.EndpointAuth.RequiresTenantIsolation)
            {
                areas.Add("cross-tenant-bola");
            }

            if (endpoint.EndpointAuth.IsOwnerScoped)
            {
                areas.Add("intra-tenant-owner-bola");
            }
        }

        if (endpoint.Transport.BindsEntityDirectly)
        {
            areas.Add("mass-assignment");
        }

        if (endpoint.RuleEngineAndSinks is { ExternalSinks.Count: > 0 } ||
            endpoint.RuleEngineAndSinks is { WorkflowNames.Count: > 0 })
        {
            areas.Add("rule-flow-and-sink-taint");
        }

        return areas;
    }

    private static string BuildEndpointSeedCode(MApiSecurityEndpointNode endpoint)
    {
        string raw = $"{endpoint.Transport.HttpMethod}_{endpoint.Transport.RouteTemplate.Trim('/')}";
        char[] sanitized = [.. raw.Select(static ch => char.IsLetterOrDigit(ch) ? ch : '_')];
        string compact = Regex.Replace(new string(sanitized), "_{2,}", "_").Trim('_');
        return string.IsNullOrWhiteSpace(compact) ? "ENDPOINT_ROOT" : compact;
    }

    private static string MapClrTypeToProliferationDataType(string clrTypeName)
    {
        if (string.IsNullOrWhiteSpace(clrTypeName))
        {
            return "string";
        }

        if (clrTypeName.Contains("Int", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("Long", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("Short", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("Byte", StringComparison.OrdinalIgnoreCase))
        {
            return "int";
        }

        if (clrTypeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("Double", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("Single", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("Float", StringComparison.OrdinalIgnoreCase))
        {
            return "decimal";
        }

        if (clrTypeName.Contains("Boolean", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clrTypeName, "bool", StringComparison.OrdinalIgnoreCase))
        {
            return "boolean";
        }

        return "string";
    }

    private static void PrintAuditSummary(
        MApiSecurityGraph graph,
        int totalFindings,
        int unsuppressedCount,
        int suppressedCount)
    {
        Table summary = new Table().Border(TableBorder.Rounded);
        summary.AddColumn("Metric");
        summary.AddColumn("Value");
        summary.AddRow("Application", Markup.Escape(graph.ApplicationName));
        summary.AddRow("Endpoints Audited", graph.Endpoints.Count.ToString(CultureInfo.InvariantCulture));
        summary.AddRow("Total Findings", totalFindings.ToString(CultureInfo.InvariantCulture));
        summary.AddRow("Unsuppressed Findings", unsuppressedCount.ToString(CultureInfo.InvariantCulture));
        summary.AddRow("Baselined Findings", suppressedCount.ToString(CultureInfo.InvariantCulture));

        AnsiConsole.Write(new Panel(summary).Header("[bold blue]Security Audit Summary[/]"));
    }

    private sealed class SyntheticSecurityProliferationBrain(ISyntheticScenarioGenerator generator) : IRuleProliferationBrain
    {
        public Task<ProliferationPlan> AnalyzeAsync(
            string seedRuleCode,
            string ruleSetJson,
            JsonElement? executionResult,
            JsonElement? factBagSnapshot,
            ProliferationContext context,
            CancellationToken ct = default)
        {
            RuleSetSchema schema = RuleSetSchemaExtractor.Extract(ruleSetJson, context.RuleSetKind);
            IReadOnlyList<NeuronScenario> generated = generator.Generate(seedRuleCode, schema, context);
            IReadOnlyList<NeuronScenario> capped = context.RemainingBudget > 0 && generated.Count > context.RemainingBudget
                ? [.. generated.Take(context.RemainingBudget)]
                : generated;

            return Task.FromResult(new ProliferationPlan
            {
                SeedRuleCode = seedRuleCode,
                Scope = context.Scope,
                AiModelUsed = "synthetic-security-fallback",
                Scenarios = capped,
                GenerationDuration = TimeSpan.Zero
            });
        }
    }
}
