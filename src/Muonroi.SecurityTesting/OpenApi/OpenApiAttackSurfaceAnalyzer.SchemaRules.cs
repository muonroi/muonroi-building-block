namespace Muonroi.SecurityTesting.OpenApi;

public static partial class OpenApiAttackSurfaceAnalyzer
{
    private const int MaxSchemaDepth = 4;

    private sealed record SchemaSignals(
        IReadOnlyList<string> SsrfFields,
        IReadOnlyList<string> MassAssignmentFields,
        IReadOnlyList<string> RaceConditionFields);

    [GeneratedRegex(@"(url|uri|webhook|callback|redirect|proxy|endpoint|target[_-]?host|remote[_-]?host|_api$)", RegexOptions.IgnoreCase)]
    private static partial Regex SsrfFieldNameRegex();

    [GeneratedRegex(@"^(roles?|is[_-]?admin|admin|is[_-]?superuser|permissions?|scopes?|tenant[_-]?id|org[_-]?id|account[_-]?balance|balance|credits?|is[_-]?verified|verified|is[_-]?approved|approved|tier|plan[_-]?id|subscription[_-]?tier|discount[_-]?rate)$", RegexOptions.IgnoreCase)]
    private static partial Regex MassAssignmentFieldRegex();

    [GeneratedRegex(@"(coupon[_-]?code|voucher[_-]?code|promo[_-]?code|redeem[_-]?code|withdraw[_-]?amount|transfer[_-]?amount|refund[_-]?amount)", RegexOptions.IgnoreCase)]
    private static partial Regex RaceFieldNameRegex();

    private static void AddSchemaDrivenRisks(
        List<OpenApiRiskFlag> risks,
        string method,
        string lowerRoute,
        bool isWrite,
        bool isAdmin,
        bool isAuthEntry,
        SchemaSignals signals)
    {
        if (signals.SsrfFields.Count > 0)
        {
            string fields = string.Join(", ", signals.SsrfFields.Take(4));
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC106,
                "High",
                "Enterprise",
                "API7:2023",
                $"SSRF risk via URL/URI fields: {fields}",
                "Enforce domain allow-lists and block loopback/link-local/RFC1918 addresses (169.254.169.254); Enterprise IAST probes outbound HTTP sinks.",
                signals.SsrfFields));
        }

        if (method is "POST" or "PUT" or "PATCH" && !isAdmin && !isAuthEntry && signals.MassAssignmentFields.Count > 0)
        {
            string fields = string.Join(", ", signals.MassAssignmentFields.Take(4));
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC104,
                "High",
                "Enterprise",
                "API3:2023",
                $"Mass Assignment / BOPLA risk via privileged properties: {fields}",
                "Bind explicit input DTOs excluding privileged properties on non-admin routes; Enterprise probes over-posting mutations.",
                signals.MassAssignmentFields));
        }

        bool isMoneyOrRace = isWrite && (MoneyOrRacePathRegex().IsMatch(lowerRoute) || signals.RaceConditionFields.Count > 0);
        if (isMoneyOrRace)
        {
            string extra = signals.RaceConditionFields.Count > 0
                ? $" ({string.Join(", ", signals.RaceConditionFields.Take(3))})"
                : string.Empty;
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC201,
                "High",
                "Enterprise",
                "API6:2023",
                $"TOCTOU race-condition & money/coupon logic target{extra}",
                "Enterprise ConcurrencyRaceConditionPack launches synchronized burst requests and negative/overflow tamper probes.",
                signals.RaceConditionFields));
        }
    }

    private static SchemaSignals InspectSchemaSignals(JsonElement root, JsonElement op)
    {
        HashSet<string> ssrf = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> mass = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> race = new(StringComparer.OrdinalIgnoreCase);

        if (op.TryGetProperty("parameters", out JsonElement paramsEl) && paramsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in paramsEl.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                string name = ReadString(p, "name") ?? string.Empty;
                string format = ReadString(p, "format") ?? string.Empty;
                if (string.IsNullOrEmpty(format) && p.TryGetProperty("schema", out JsonElement ps) && ps.ValueKind == JsonValueKind.Object)
                {
                    format = ReadString(ps, "format") ?? string.Empty;
                }
                if (IsSsrfField(name, format)) ssrf.Add(name);
                if (string.Equals(ReadString(p, "in"), "body", StringComparison.OrdinalIgnoreCase) &&
                    p.TryGetProperty("schema", out JsonElement bodySchema) && bodySchema.ValueKind == JsonValueKind.Object)
                {
                    WalkSchema(root, bodySchema, 0, ssrf, mass, race);
                }
            }
        }

        if (TryGetRequestBodySchema(op, out JsonElement reqSchema))
        {
            WalkSchema(root, reqSchema, 0, ssrf, mass, race);
        }

        return new SchemaSignals([.. ssrf], [.. mass], [.. race]);
    }

    private static void WalkSchema(
        JsonElement root,
        JsonElement schema,
        int depth,
        HashSet<string> ssrf,
        HashSet<string> mass,
        HashSet<string> race)
    {
        if (depth > MaxSchemaDepth || schema.ValueKind != JsonValueKind.Object) return;
        JsonElement resolved = ResolveRef(root, schema);

        if (resolved.TryGetProperty("allOf", out JsonElement allOf) && allOf.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement sub in allOf.EnumerateArray())
            {
                WalkSchema(root, sub, depth + 1, ssrf, mass, race);
            }
        }

        if (resolved.TryGetProperty("properties", out JsonElement props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in props.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                JsonElement propSchema = ResolveRef(root, prop.Value);
                string format = ReadString(propSchema, "format") ?? string.Empty;
                if (IsSsrfField(prop.Name, format)) ssrf.Add(prop.Name);
                if (MassAssignmentFieldRegex().IsMatch(prop.Name)) mass.Add(prop.Name);
                if (RaceFieldNameRegex().IsMatch(prop.Name)) race.Add(prop.Name);

                if (propSchema.TryGetProperty("properties", out _) || propSchema.TryGetProperty("allOf", out _))
                {
                    WalkSchema(root, propSchema, depth + 1, ssrf, mass, race);
                }
                else if (propSchema.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Object)
                {
                    WalkSchema(root, items, depth + 1, ssrf, mass, race);
                }
            }
        }
    }

    private static bool IsSsrfField(string name, string format)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (format.Equals("uri", StringComparison.OrdinalIgnoreCase)
            || format.Equals("url", StringComparison.OrdinalIgnoreCase)
            || format.Equals("uri-reference", StringComparison.OrdinalIgnoreCase)
            || format.Equals("iri", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return SsrfFieldNameRegex().IsMatch(name);
    }

    private static bool HasUnboundedPagination(JsonElement op, out IReadOnlyList<string> matchedParams)
    {
        List<string> found = [];
        if (op.TryGetProperty("parameters", out JsonElement paramsEl) && paramsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in paramsEl.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                string rawName = ReadString(p, "name") ?? string.Empty;
                string name = rawName.ToLowerInvariant();
                if (!PaginationParamNames.Contains(name)) continue;
                bool hasMax = p.TryGetProperty("maximum", out _)
                    || (p.TryGetProperty("schema", out JsonElement s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("maximum", out _));
                if (!hasMax) found.Add(rawName);
            }
        }

        matchedParams = found;
        return found.Count > 0;
    }

    private static bool HasUnboundedWriteBody(JsonElement root, JsonElement op)
    {
        if (TryGetRequestBodySchema(op, out JsonElement schema))
        {
            return !SchemaHasBounds(root, schema, 0);
        }

        return op.TryGetProperty("requestBody", out JsonElement body) && body.ValueKind == JsonValueKind.Object;
    }

    private static bool SchemaHasBounds(JsonElement root, JsonElement schema, int depth)
    {
        if (depth > MaxSchemaDepth || schema.ValueKind != JsonValueKind.Object) return true;
        JsonElement resolved = ResolveRef(root, schema);
        if (resolved.TryGetProperty("maxLength", out _) || resolved.TryGetProperty("maximum", out _)) return true;
        if (resolved.TryGetProperty("properties", out JsonElement props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in props.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Object &&
                    (p.Value.TryGetProperty("maxLength", out _) || p.Value.TryGetProperty("maximum", out _) || p.Value.TryGetProperty("enum", out _)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetRequestBodySchema(JsonElement op, out JsonElement schema)
    {
        if (op.TryGetProperty("requestBody", out JsonElement body) && body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty media in content.EnumerateObject())
            {
                if (media.Value.ValueKind == JsonValueKind.Object &&
                    media.Value.TryGetProperty("schema", out JsonElement s) && s.ValueKind == JsonValueKind.Object)
                {
                    schema = s;
                    return true;
                }
            }
        }

        schema = default;
        return false;
    }

    private static JsonElement ResolveRef(JsonElement root, JsonElement schema)
    {
        string? refPath = ReadString(schema, "$ref");
        if (string.IsNullOrWhiteSpace(refPath) || !refPath.StartsWith("#/", StringComparison.Ordinal))
        {
            return schema;
        }

        JsonElement current = root;
        foreach (string rawSeg in refPath[2..].Split('/'))
        {
            string seg = rawSeg.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(seg, out JsonElement next))
            {
                return schema;
            }
            current = next;
        }

        return current.ValueKind == JsonValueKind.Object ? current : schema;
    }
}
