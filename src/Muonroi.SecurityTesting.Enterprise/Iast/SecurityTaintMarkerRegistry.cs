namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Immutable record mapping a unique planted taint/SSRF probe marker back to the exact request,
/// endpoint, field path, and optional polymorphic subtype that planted it (Aspect 4 / A4-3 &amp; A4-4).
/// </summary>
public sealed record PlantedTaintMarker(
    string MarkerToken,
    string ProbeId,
    string EndpointId,
    string HttpMethod,
    string? ResolvedRoute,
    string FieldPath,
    string? SubtypeName,
    string Persona,
    string? ControllerTypeName,
    string? ActionMethodName,
    DateTimeOffset PlantedAtUtc);

/// <summary>
/// Thread-safe singleton registry correlating unique planted taint/SSRF markers
/// (<c>__MUONROI_TAINT_{field}_p{seq}__</c>) back to their originating HTTP request and field,
/// enabling deterministic attribution of delayed/background sinks (rules, webhooks, restore jobs)
/// long after the originating request scope has completed (Aspect 4 / A4-3 &amp; A4-4).
/// </summary>
public sealed class SecurityTaintMarkerRegistry
{
    private long _probeSequence;
    private readonly ConcurrentDictionary<string, PlantedTaintMarker> _markersByToken = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the number of markers registered in this audit run.</summary>
    public int Count => _markersByToken.Count;

    /// <summary>
    /// Mints a new unique probe-ID marker token and registers its originating endpoint and field metadata.
    /// </summary>
    public PlantedTaintMarker Register(
        string fieldName,
        string endpointId,
        string httpMethod,
        string? resolvedRoute,
        string fieldPath,
        string? subtypeName,
        string persona,
        string? controllerTypeName,
        string? actionMethodName)
    {
        long seq = Interlocked.Increment(ref _probeSequence);
        string probeId = $"p{seq.ToString(CultureInfo.InvariantCulture)}";
        string token = DbCommandTaintInterceptor.CreateProbeCanary(fieldName, probeId);

        PlantedTaintMarker marker = new(
            MarkerToken: token,
            ProbeId: probeId,
            EndpointId: endpointId,
            HttpMethod: httpMethod,
            ResolvedRoute: resolvedRoute,
            FieldPath: fieldPath,
            SubtypeName: subtypeName,
            Persona: persona,
            ControllerTypeName: controllerTypeName,
            ActionMethodName: actionMethodName,
            PlantedAtUtc: DateTimeOffset.UtcNow);

        _markersByToken[token] = marker;
        return marker;
    }

    /// <summary>
    /// Extracts any <c>__MUONROI_TAINT_*__</c> token present in <paramref name="text"/> (such as an outbound
    /// URI or raw SQL command) and resolves it to its originating <see cref="PlantedTaintMarker"/>.
    /// </summary>
    public bool TryResolveMarkerInText(string? text, out PlantedTaintMarker? marker)
    {
        marker = null;
        if (string.IsNullOrWhiteSpace(text) || _markersByToken.IsEmpty)
        {
            return false;
        }

        int searchFrom = 0;
        while (searchFrom < text.Length)
        {
            int start = text.IndexOf(DbCommandTaintInterceptor.TaintPrefix, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                break;
            }

            int afterPrefix = start + DbCommandTaintInterceptor.TaintPrefix.Length;
            int firstEnd = text.IndexOf("__", afterPrefix, StringComparison.Ordinal);
            if (firstEnd > start)
            {
                int probeStart = firstEnd + 2;
                if (probeStart < text.Length && text[probeStart] == 'p')
                {
                    int secondEnd = text.IndexOf("__", probeStart, StringComparison.Ordinal);
                    if (secondEnd > probeStart && secondEnd - probeStart <= 16)
                    {
                        string fullCandidate = text[start..(secondEnd + 2)];
                        if (_markersByToken.TryGetValue(fullCandidate, out PlantedTaintMarker? fullFound))
                        {
                            marker = fullFound;
                            return true;
                        }
                    }
                }

                string candidate = text[start..(firstEnd + 2)];
                if (_markersByToken.TryGetValue(candidate, out PlantedTaintMarker? found))
                {
                    marker = found;
                    return true;
                }

                searchFrom = firstEnd + 2;
            }
            else
            {
                break;
            }
        }

        return false;
    }

    /// <summary>Clears all registered markers.</summary>
    public void Reset() => _markersByToken.Clear();
}
