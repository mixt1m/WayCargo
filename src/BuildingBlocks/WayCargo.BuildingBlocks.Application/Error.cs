using System.Collections.Immutable;

namespace WayCargo.BuildingBlocks.Application;

public sealed record Error(
    string Code,
    Guid? ResourceId = null,
    ImmutableDictionary<string, ImmutableArray<string>>? Errors = null);

public static class ErrorCodes
{
    public const string BadRequest = nameof(BadRequest);
    public const string Unauthorized = nameof(Unauthorized);
    public const string Forbidden = nameof(Forbidden);
    public const string NotFound = nameof(NotFound);
    public const string StaleVersion = nameof(StaleVersion);
    public const string StateConflict = nameof(StateConflict);
    public const string VehicleBusy = nameof(VehicleBusy);
    public const string DriverBusy = nameof(DriverBusy);
    public const string TripDepartureNotReached = nameof(TripDepartureNotReached);
    public const string TripCargoOnboard = nameof(TripCargoOnboard);
    public const string TripOrdersOutstanding = nameof(TripOrdersOutstanding);
    public const string TermsChanged = nameof(TermsChanged);
    public const string Expired = nameof(Expired);
    public const string InvalidInput = nameof(InvalidInput);
    public const string ProviderUnavailable = nameof(ProviderUnavailable);
    public const string QuotaExceeded = nameof(QuotaExceeded);
    public const string PreconditionFailed = nameof(PreconditionFailed);
    public const string PreconditionRequired = nameof(PreconditionRequired);
    public const string PayloadTooLarge = nameof(PayloadTooLarge);
    public const string UnsupportedMediaType = nameof(UnsupportedMediaType);
    public const string InvalidProviderResponse = nameof(InvalidProviderResponse);
    public const string UnsupportedProfile = nameof(UnsupportedProfile);
    public const string NoRoute = nameof(NoRoute);
    public const string ProvenInfeasible = nameof(ProvenInfeasible);
    public const string NotFoundWithinBudget = nameof(NotFoundWithinBudget);
    public const string NeedsManualReview = nameof(NeedsManualReview);
    public const string InvalidCredentials = nameof(InvalidCredentials);
    public const string MfaRequired = nameof(MfaRequired);
    public const string EmailNotConfirmed = nameof(EmailNotConfirmed);
    public const string AccountSuspended = nameof(AccountSuspended);
}
