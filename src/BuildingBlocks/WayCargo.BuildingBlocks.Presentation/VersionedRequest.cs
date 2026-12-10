using Microsoft.AspNetCore.Http;

using WayCargo.BuildingBlocks.Application;

namespace WayCargo.BuildingBlocks.Presentation;

public static class VersionedRequest
{
    public static string ReadKey(HttpRequest request)
    {
        var key = request.Headers["Idempotency-Key"];
        if (key.Count != 1 || key[0] is not { Length: > 0 and <= 128 } value ||
            value.Any(character => character is < '!' or > '~' or ','))
            throw new ContractFailure(ErrorCodes.BadRequest);
        return value;
    }

    public static void CheckVersion(HttpRequest request, long version)
    {
        if (VersionETag.CheckIfMatch(request.Headers.IfMatch, version) is { } error)
            throw new ContractFailure(error.Code);
    }

    public static async Task<IResult> HandleAsync(HttpContext http, Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (ContractFailure failure) { return HttpProblems.FromError(http, new(failure.Code)); }
    }
}
