namespace Muonroi.SecurityTesting.Auth;

/// <summary>
/// Delegate-based <see cref="ISecurityAuthAdapter"/> enabling custom authentication schemes to be wired
/// concisely via a lambda without implementing a dedicated adapter class.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class DelegateAuthAdapter : ISecurityAuthAdapter
{
    private readonly Func<SecurityPersonaAuthRequest, CancellationToken, Task<SecurityAuthEnvelope>> _authenticateAsync;
    private readonly Func<SecurityPersonaDescriptor, bool>? _supportsPersona;

    /// <summary>
    /// Initializes a new instance of the <see cref="DelegateAuthAdapter"/> class using an asynchronous delegate.
    /// </summary>
    /// <param name="schemeName">Short diagnostic name for the authentication scheme.</param>
    /// <param name="authenticateAsync">Async delegate producing a <see cref="SecurityAuthEnvelope"/> for each persona request.</param>
    /// <param name="supportsPersona">Optional predicate indicating which personas are supported; defaults to supporting all personas.</param>
    public DelegateAuthAdapter(
        string schemeName,
        Func<SecurityPersonaAuthRequest, CancellationToken, Task<SecurityAuthEnvelope>> authenticateAsync,
        Func<SecurityPersonaDescriptor, bool>? supportsPersona = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemeName);
        ArgumentNullException.ThrowIfNull(authenticateAsync);

        SchemeName = schemeName;
        _authenticateAsync = authenticateAsync;
        _supportsPersona = supportsPersona;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DelegateAuthAdapter"/> class using a synchronous delegate.
    /// </summary>
    /// <param name="schemeName">Short diagnostic name for the authentication scheme.</param>
    /// <param name="authenticate">Synchronous delegate producing a <see cref="SecurityAuthEnvelope"/> for each persona request.</param>
    /// <param name="supportsPersona">Optional predicate indicating which personas are supported; defaults to supporting all personas.</param>
    public DelegateAuthAdapter(
        string schemeName,
        Func<SecurityPersonaAuthRequest, SecurityAuthEnvelope> authenticate,
        Func<SecurityPersonaDescriptor, bool>? supportsPersona = null)
        : this(
            schemeName,
            CreateAsyncDelegate(authenticate),
            supportsPersona)
    {
    }

    /// <inheritdoc />
    public string SchemeName { get; }

    /// <summary>
    /// Gets or initializes an optional callback invoked when dynamic session-canary detection observes
    /// that a mutating probe (for example logout/revoke) invalidated the owner session.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, Task<bool>>? OwnerSessionRecoveryAsync { get; init; }

    /// <inheritdoc />
    public bool SupportsPersona(SecurityPersonaDescriptor persona)
        => _supportsPersona is null || _supportsPersona(persona);

    /// <inheritdoc />
    public Task<SecurityAuthEnvelope> AuthenticateAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _authenticateAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> TryRecoverOwnerSessionAsync(
        IServiceProvider hostServices,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostServices);
        return OwnerSessionRecoveryAsync is not null
            ? OwnerSessionRecoveryAsync(hostServices, cancellationToken)
            : Task.FromResult(false);
    }

    private static Func<SecurityPersonaAuthRequest, CancellationToken, Task<SecurityAuthEnvelope>> CreateAsyncDelegate(
        Func<SecurityPersonaAuthRequest, SecurityAuthEnvelope> authenticate)
    {
        ArgumentNullException.ThrowIfNull(authenticate);
        return (request, _) => Task.FromResult(authenticate(request));
    }
}
