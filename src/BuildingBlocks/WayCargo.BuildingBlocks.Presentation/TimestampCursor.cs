using System.Globalization;
using System.Text;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

using WayCargo.BuildingBlocks.Application;

namespace WayCargo.BuildingBlocks.Presentation;

public sealed record TimestampCursor(DateTimeOffset At, Guid Id)
{
    public string Encode() => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"{At.UtcTicks}:{Id:D}")));

    public static (int Limit, TimestampCursor? After) Read(IQueryCollection query)
    {
        int limit = 50;
        if (query.TryGetValue("limit", out var rawLimit) &&
            (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
                limit is < 1 or > 100))
            throw new ContractFailure(ErrorCodes.BadRequest);

        string cursor = query["cursor"].ToString();
        if (cursor.Length == 0) return (limit, null);
        if (cursor.Length > 100) throw new ContractFailure(ErrorCodes.BadRequest);

        try
        {
            string value = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(cursor));
            int separator = value.IndexOf(':');
            if (separator > 0 &&
                long.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) &&
                ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks &&
                Guid.TryParseExact(value.AsSpan(separator + 1), "D", out var id))
                return (limit, new(new DateTimeOffset(ticks, TimeSpan.Zero), id));
        }
        catch (FormatException)
        {
            throw new ContractFailure(ErrorCodes.BadRequest);
        }

        throw new ContractFailure(ErrorCodes.BadRequest);
    }
}
