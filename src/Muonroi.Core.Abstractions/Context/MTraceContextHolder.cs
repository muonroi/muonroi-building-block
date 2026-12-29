// Public only as a cross-package internal contract ([EditorBrowsable(Never)]); not consumer API.
#pragma warning disable CS1591
namespace Muonroi.Core.Abstractions.Context;

/// <summary>
/// Holds the active trace session in an AsyncLocal context.
/// Internal to prevent direct manipulation outside of proper scopes.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class MTraceContextHolder
{
    public static readonly AsyncLocal<ITraceSession?> Current = new();
}
