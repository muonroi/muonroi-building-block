namespace Muonroi.Governance.Enterprise.License;

/// <summary>
/// Handles online license activation to generate activation proofs.
///
/// ACTIVATION WORKFLOW:
/// 1. Development/CI-CD (internet available):
///    - Developer runs `dotnet build` or `dotnet run`
///    - LicenseActivator connects to Muonroi server
///    - Server validates license and returns signed activation proof
///    - Proof saved to licenses/activation_proof.json
///
/// 2. Production (offline):
///    - Application loads pre-generated activation_proof.json
///    - Verifies signature offline (no internet needed)
///    - Works in air-gapped environments
///
/// This leverages the natural deployment pipeline where dev/staging has internet access.
///
/// MACHINE BINDING: the proof is signed for the fingerprint of the activating host and only verifies where
/// <see cref="ILicenseFingerprintProvider"/> yields the same value. With the default
/// <c>LicenseFingerprintScope.MachineAndProject</c> the proof works only on the machine that activated; to
/// activate in CI and ship the proof to other machines, set <c>FingerprintScope = ProjectOnly</c> (binds to
/// application name + ProjectSeed + FingerprintSalt instead of hardware).
/// </summary>
public sealed class LicenseActivator(
    IHttpClientFactory httpClientFactory,
    LicenseConfigs configs,
    IMJsonSerializeService jsonSerializeService,
    IAssemblyHashCollector assemblyHashCollector,
    IHostEnvironment? hostEnvironment = null,
    IMLog<LicenseActivator>? logger = null,
    ILicenseFingerprintProvider? fingerprintProvider = null)
{
    // Must be the same provider the verifier uses at runtime: the proof is bound to this fingerprint.
    private readonly ILicenseFingerprintProvider _fingerprintProvider =
        fingerprintProvider ?? new FingerprintProvider(configs, hostEnvironment);

    private readonly string _basePath = !string.IsNullOrWhiteSpace(hostEnvironment?.ContentRootPath)
        ? hostEnvironment.ContentRootPath
        : AppDomain.CurrentDomain.BaseDirectory;

    /// <summary>
    /// Attempts to activate the license online and save the activation proof.
    /// Returns true if activation succeeded, false otherwise.
    /// </summary>
    public async Task<bool> TryActivateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            ActivationProof proof = await ActivateAsync(cancellationToken);
            return proof != null;
        }
        catch (Exception ex)
        {
            logger?.Error(ex, "[License] Activation failed - will retry later or use offline mode");
            return false;
        }
    }

    /// <summary>
    /// Activates the license online and generates an activation proof.
    /// Throws exceptions on failure.
    /// </summary>
    public async Task<ActivationProof> ActivateAsync(CancellationToken cancellationToken = default)
    {
        logger?.Info("[License] Starting online activation...");

        // 1. Read license key
        string? licenseKey = await ReadLicenseKeyAsync();
        if (string.IsNullOrEmpty(licenseKey))
        {
            throw new LicenseException("License key not found. Please configure LicenseFilePath in appsettings.json");
        }

        // 2. Prepare activation request
        ActivationRequest request = new()
        {
            LicenseKey = licenseKey,
            MachineFingerprint = _fingerprintProvider.GetFingerprint(),
            ProductVersion = GetProductVersion(),
            ActivationTime = DateTimeOffset.UtcNow,
            Environment = GetEnvironmentName(),
            AssemblyManifest = configs.SkipAssemblyWhitelist ? [] : assemblyHashCollector.Collect()
        };

        // 3. Send activation request to server
        HttpClient client = httpClientFactory.CreateClient("LicenseServer");
        string activationUrl = configs.Online.Endpoint ?? "https://license.muonroi.com";
        string endpoint = $"{activationUrl.TrimEnd('/')}/api/v1/activate";

        logger?.Info("[License] Connecting to activation server: {Endpoint}", endpoint);

        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync(endpoint, request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new LicenseException(
                $"Cannot connect to license server at {endpoint}. " +
                "Please ensure internet connectivity during first activation. " +
                $"Error: {ex.Message}", ex);
        }

        // 4. Handle response
        if (!response.IsSuccessStatusCode)
        {
            string errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new LicenseException(
                $"Activation failed: {response.StatusCode}. " +
                $"Error: {errorContent}");
        }

        ActivationResponse? activationResponse = await response.Content.ReadFromJsonAsync<ActivationResponse>(cancellationToken: cancellationToken);

        if (activationResponse == null || !activationResponse.Success || activationResponse.Proof == null)
        {
            throw new LicenseException(
                $"Activation failed: {activationResponse?.Error ?? "Unknown error"}");
        }

        // 5. Save activation proof
        ActivationProof proof = activationResponse.Proof;
        await SaveActivationProofAsync(proof);

        // 6. Save activation JWT for frontend license verification
        if (!string.IsNullOrEmpty(activationResponse.ActivationJwt))
        {
            await SaveActivationJwtAsync(activationResponse.ActivationJwt);
        }

        // 7. Download and save RSA public key for offline signature verification
        await TryDownloadPublicKeyAsync(activationUrl, cancellationToken);

        logger?.Info(
            "[License] Activation successful - Org: {Organization} Tier: {Tier} ValidUntil: {ExpiresAt:yyyy-MM-dd} ProofPath: {ProofPath}",
            proof.OrganizationName,
            proof.Tier,
            proof.ExpiresAt,
            GetActivationProofPath());

        if (!string.IsNullOrEmpty(activationResponse.Message))
        {
            logger?.Info("[License] Server message: {Message}", activationResponse.Message);
        }

        return proof;
    }

    /// <summary>
    /// Saves the activation proof to disk.
    /// </summary>
    private async Task SaveActivationProofAsync(ActivationProof proof)
    {
        string proofPath = GetActivationProofPath();
        string? directory = Path.GetDirectoryName(proofPath);

        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = jsonSerializeService.Serialize(proof);

        await File.WriteAllTextAsync(proofPath, json);

        logger?.Debug("[License] Activation proof saved to: {Path}", proofPath);
    }

    /// <summary>
    /// Saves the activation JWT to disk for frontend license verification.
    /// </summary>
    private async Task SaveActivationJwtAsync(string jwt)
    {
        string jwtPath = GetActivationJwtPath();
        string? directory = Path.GetDirectoryName(jwtPath);

        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(jwtPath, jwt);

        logger?.Debug("[License] Activation JWT saved to: {Path}", jwtPath);
    }

    /// <summary>
    /// Gets the path where activation JWT should be saved.
    /// </summary>
    private string GetActivationJwtPath()
    {
        string configuredPath = configs.ActivationJwtPath ?? "licenses/activation_jwt.txt";

        return Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(_basePath, configuredPath);
    }

    /// <summary>
    /// Downloads the RSA public key from the License Server for offline signature verification.
    /// </summary>
    private async Task TryDownloadPublicKeyAsync(string activationUrl, CancellationToken cancellationToken)
    {
        try
        {
            string publicKeyUrl = $"{activationUrl.TrimEnd('/')}/api/v1/signing-key/public";
            HttpClient client = httpClientFactory.CreateClient("LicenseServer");
            HttpResponseMessage response = await client.GetAsync(publicKeyUrl, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger?.Warn("[License] Failed to download public key: {Status}", response.StatusCode);
                return;
            }

            string publicKeyPem = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(publicKeyPem))
            {
                return;
            }

            string keyPath = GetPublicKeyPath();
            string? directory = Path.GetDirectoryName(keyPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(keyPath, publicKeyPem, cancellationToken);
            logger?.Info("[License] Public key saved to: {Path}", keyPath);
        }
        catch (Exception ex)
        {
            logger?.Warn("[License] Could not download public key (offline verification may fail): {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Gets the path where the signing public key should be saved.
    /// </summary>
    private string GetPublicKeyPath()
    {
        string configuredPath = configs.PublicKeyPath ?? "licenses/public_key.pem";

        return Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(_basePath, configuredPath);
    }

    /// <summary>
    /// Reads the license key from configuration.
    /// Supports multiple sources: direct config property, file, or environment variable.
    /// </summary>
    private async Task<string?> ReadLicenseKeyAsync()
    {
        // 1. Try reading from file
        if (!string.IsNullOrEmpty(configs.LicenseFilePath))
        {
            string filePath = Path.IsPathRooted(configs.LicenseFilePath)
                ? configs.LicenseFilePath
                : Path.Combine(_basePath, configs.LicenseFilePath);

            if (File.Exists(filePath))
            {
                try
                {
                    string content = await File.ReadAllTextAsync(filePath);
                    string trimmed = content.Trim();

                    // JSON license file: the license server's generate response uses camelCase
                    // ({ "licenseKey": "...", ... }) while older files use PascalCase
                    // ({ "LicenseKey": "..." }), so match the property name case-insensitively
                    // and also look inside nested objects (e.g. { "license": { "licenseKey": ... } }).
                    if (trimmed.StartsWith("{"))
                    {
                        using JsonDocument doc = JsonDocument.Parse(content);
                        string? jsonKey = FindLicenseKey(doc.RootElement);
                        if (!string.IsNullOrWhiteSpace(jsonKey))
                        {
                            return jsonKey.Trim();
                        }

                        // A JSON object without a license key is not itself a raw key: sending the
                        // whole file to the server only fails activation obscurely. Fall through
                        // to the environment variable / "not found" error instead.
                        logger?.Warn(
                            "[License] License file {Path} is JSON but contains no licenseKey property",
                            filePath);
                    }
                    else if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        // Otherwise, treat entire file as license key
                        return trimmed;
                    }
                }
                catch (Exception ex)
                {
                    logger?.Error(ex, "[License] Failed to read license file: {Path}", filePath);
                }
            }
        }

        // 2. Try environment variable (legacy/explicit fallback)
        string? envKey = Environment.GetEnvironmentVariable("MUONROI_LICENSE_KEY");
        if (!string.IsNullOrEmpty(envKey))
        {
            return envKey;
        }

        // 3. No license key found
        return null;
    }

    /// <summary>
    /// Finds a string "licenseKey" property (any casing) in a JSON value, searching
    /// breadth-first so a top-level key wins over one nested in a wrapper object.
    /// </summary>
    private static string? FindLicenseKey(JsonElement root)
    {
        Queue<JsonElement> pending = new();
        pending.Enqueue(root);

        while (pending.Count > 0)
        {
            JsonElement element = pending.Dequeue();

            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, "licenseKey", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                    {
                        return property.Value.GetString();
                    }
                }

                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        pending.Enqueue(property.Value);
                    }
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        pending.Enqueue(item);
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the product version from assembly.
    /// </summary>
    private static string GetProductVersion()
    {
        try
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            Version? version = assembly.GetName().Version;
            return version?.ToString() ?? "1.0.0";
        }
        catch
        {
            return "1.0.0";
        }
    }

    /// <summary>
    /// Gets the current environment name.
    /// </summary>
    private static string GetEnvironmentName()
    {
        string? env = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        return env ?? "Production";
    }

    /// <summary>
    /// Gets the path where activation proof should be saved.
    /// </summary>
    private string GetActivationProofPath()
    {
        string configuredPath = configs.ActivationProofPath ?? "licenses/activation_proof.json";

        return Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(_basePath, configuredPath);
    }
}
