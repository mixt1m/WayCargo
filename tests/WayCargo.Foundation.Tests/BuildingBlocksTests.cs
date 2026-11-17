using Microsoft.AspNetCore.Http;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Presentation;

namespace WayCargo.Foundation.Tests;

public sealed class BuildingBlocksTests
{
    [Fact]
    public void ResultKeepsSuccessAndFailureSeparate()
    {
        Error error = new(ErrorCodes.StaleVersion, Guid.CreateVersion7());
        Result<string> success = Result<string>.Success("ok");
        Result<string> failure = Result<string>.Failure(error);
        Assert.True(success.IsSuccess);
        Assert.Equal("ok", success.Value);
        Assert.Throws<InvalidOperationException>(() => success.Error);
        Assert.False(failure.IsSuccess);
        Assert.Same(error, failure.Error);
        Assert.Throws<InvalidOperationException>(() => failure.Value);

        Assert.True(Result.Success().IsSuccess);
        Assert.Same(error, Result.Failure(error).Error);
        Assert.Throws<ArgumentNullException>(() => Result.Failure(null!));
    }

    [Fact]
    public void ContractFailureRetainsCodeAndResourceId()
    {
        Guid id = Guid.CreateVersion7();
        ContractFailure failure = new(ErrorCodes.TermsChanged, id);
        Assert.Equal(new Error(ErrorCodes.TermsChanged, id), failure.ToError());
        Assert.IsNotAssignableFrom<OperationCanceledException>(failure);
    }

    [Theory]
    [InlineData(ErrorCodes.InvalidCredentials, 401)]
    [InlineData(ErrorCodes.MfaRequired, 401)]
    [InlineData(ErrorCodes.EmailNotConfirmed, 403)]
    [InlineData(ErrorCodes.AccountSuspended, 403)]
    [InlineData(ErrorCodes.Forbidden, 403)]
    [InlineData(ErrorCodes.NotFound, 404)]
    [InlineData(ErrorCodes.StaleVersion, 409)]
    [InlineData(ErrorCodes.TermsChanged, 409)]
    [InlineData(ErrorCodes.Expired, 409)]
    [InlineData(ErrorCodes.ProvenInfeasible, 409)]
    [InlineData(ErrorCodes.NotFoundWithinBudget, 409)]
    [InlineData(ErrorCodes.NeedsManualReview, 409)]
    [InlineData(ErrorCodes.PreconditionFailed, 412)]
    [InlineData(ErrorCodes.InvalidInput, 422)]
    [InlineData(ErrorCodes.NoRoute, 422)]
    [InlineData(ErrorCodes.UnsupportedProfile, 422)]
    [InlineData(ErrorCodes.PreconditionRequired, 428)]
    [InlineData(ErrorCodes.QuotaExceeded, 429)]
    [InlineData(ErrorCodes.ProviderUnavailable, 503)]
    [InlineData(ErrorCodes.InvalidProviderResponse, 503)]
    public void ExpectedErrorsMapToProblemDetails(string code, int status)
    {
        DefaultHttpContext context = new() { TraceIdentifier = "trace" };
        var result = HttpProblems.FromError(context, new Error(code), TimeSpan.FromMilliseconds(1500));
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(code, result.ProblemDetails.Extensions["code"]);
        Assert.Equal("trace", result.ProblemDetails.Extensions["traceId"]);
        Assert.Equal(status == 429 ? "2" : "", context.Response.Headers.RetryAfter.ToString());
    }

    [Theory]
    [InlineData(null, ErrorCodes.PreconditionRequired)]
    [InlineData("invalid", ErrorCodes.BadRequest)]
    [InlineData("\"1\"", ErrorCodes.PreconditionFailed)]
    [InlineData("W/\"9007199254740993\"", ErrorCodes.PreconditionFailed)]
    [InlineData("*", ErrorCodes.PreconditionFailed)]
    [InlineData("\"9007199254740993\"", null)]
    [InlineData("\"1\", \"9007199254740993\"", null)]
    public void IfMatchRequiresTheExpectedStrongVersion(string? header, string? code)
    {
        const long version = 9007199254740993;
        Assert.Equal(code, VersionETag.CheckIfMatch(header, version)?.Code);
        Assert.Equal("\"9007199254740993\"", VersionETag.Format(version));
    }

    [Theory]
    [InlineData(-91, 0)]
    [InlineData(0, 181)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void PointRequiresFiniteWgs84Coordinates(double latitude, double longitude)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Point(latitude, longitude));
    }
}
