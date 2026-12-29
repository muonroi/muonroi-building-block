namespace Muonroi.Core.Abstractions.Response;

/// <summary>
/// ASP.NET Core action-result conversion for <see cref="MVoidMethodResult"/> /
/// <see cref="MResponse{T}"/>. Before the core-purity split this was the
/// instance method <c>GetActionResult()</c> on those types in
/// <c>Muonroi.Core.Abstractions</c>; it is now an extension method with the
/// same name, namespace and behaviour, so call sites compile unchanged once
/// this package is referenced.
/// </summary>
public static class MResponseActionResultExtensions
{
    /// <summary>
    /// Returns an action result based on the result.
    /// </summary>
    /// <param name="result">The method result.</param>
    /// <returns>The action result.</returns>
    public static IActionResult GetActionResult(this MVoidMethodResult result)
    {
        MGuard.NotNull(result);
        ObjectResult objectResult = new(result)
        {
            StatusCode = result.StatusCode ?? StatusCodes.Status200OK
        };
        return objectResult;
    }

    /// <summary>
    /// Returns an action result based on the response.
    /// </summary>
    /// <typeparam name="T">The type of the result.</typeparam>
    /// <param name="response">The response.</param>
    /// <returns>The action result.</returns>
    public static IActionResult GetActionResult<T>(this MResponse<T> response)
    {
        MGuard.NotNull(response);
        ObjectResult objectResult = new(response)
        {
            StatusCode = response.StatusCode ?? StatusCodes.Status200OK
        };
        return objectResult;
    }
}
