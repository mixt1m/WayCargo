using System.Globalization;

using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

using WayCargo.BuildingBlocks.Application;

namespace WayCargo.BuildingBlocks.Presentation;

public static class VersionETag
{
    public static string Format(long version)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        return $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";
    }

    public static Error? CheckIfMatch(StringValues ifMatch, long version)
    {
        string expected = Format(version);
        if (StringValues.IsNullOrEmpty(ifMatch))
        {
            return new(ErrorCodes.PreconditionRequired);
        }

        if (!EntityTagHeaderValue.TryParseStrictList([ifMatch.ToString()], out var tags) || tags.Count == 0)
        {
            return new(ErrorCodes.BadRequest);
        }

        // A state-changing request must identify the version it expects.
        return tags.Any(tag => !tag.IsWeak && tag.Tag.Equals(expected, StringComparison.Ordinal))
            ? null
            : new(ErrorCodes.PreconditionFailed);
    }
}
