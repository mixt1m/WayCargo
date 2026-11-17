using System.Text.Json;

using Microsoft.AspNetCore.Http;

using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;
using WayCargo.Identity.Infrastructure;
using WayCargo.Identity.Presentation;

namespace WayCargo.Identity.Tests;

public sealed class IdentityUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RefreshRotationKeepsTheFamilyAndDetectsReuse()
    {
        var (first, token) = RefreshSession.Start(Guid.CreateVersion7(), Now, TimeSpan.FromDays(30));
        Assert.Equal(RefreshSession.Hash(token), first.TokenHash);
        Assert.Equal(64, first.TokenHash.Length);
        Assert.Equal(RefreshOutcome.Valid, first.Evaluate(Now));

        var (second, secondToken) = first.Rotate(Now.AddMinutes(1), TimeSpan.FromDays(30));
        Assert.Equal(first.FamilyId, second.FamilyId);
        Assert.Equal(second.Id, first.ReplacedBy);
        Assert.NotEqual(token, secondToken);
        Assert.Equal(RefreshOutcome.Reused, first.Evaluate(Now.AddMinutes(2)));
        Assert.Throws<InvalidOperationException>(() => first.Rotate(Now.AddMinutes(2), TimeSpan.FromDays(30)));
        Assert.Equal(RefreshOutcome.Expired, second.Evaluate(Now.AddDays(31)));
    }

    [Theory]
    [InlineData(new[] { BusinessRole.Shipper }, true)]
    [InlineData(new[] { BusinessRole.Driver, BusinessRole.Shipper }, true)]
    [InlineData(new BusinessRole[0], false)]
    [InlineData(new[] { BusinessRole.Administrator }, false)]
    [InlineData(new[] { BusinessRole.Driver, BusinessRole.Driver }, false)]
    public void SelfServiceRolesExcludeAdministrator(BusinessRole[] roles, bool expected) =>
        Assert.Equal(expected, AccountRules.AreSelfServiceRoles(roles));

    [Fact]
    public void SuspensionChangesTheVersionOnce()
    {
        var account = UserAccount.Create("a@b.test", "A", Now);
        account.Suspend("reason", Now);
        Assert.Equal(2, account.Version);
        Assert.False(account.ToSnapshot([BusinessRole.Driver]).Enabled);
        Assert.Throws<InvalidOperationException>(() => account.Suspend("again", Now));
    }

    [Theory]
    [InlineData("NormalizedEmail", "normalized_email")]
    [InlineData("Id", "id")]
    [InlineData("TwoFactorEnabled", "two_factor_enabled")]
    [InlineData("SecurityStamp", "security_stamp")]
    public void ColumnsUseSnakeCase(string property, string column) =>
        Assert.Equal(column, IdentityStoreContext.Snake(property));

    [Fact]
    public void ProfilePatchAcceptsOnlyKnownMembers()
    {
        var patch = IdentityEndpoints.ParsePatch(JsonDocument.Parse("""{"phone":null,"roles":["Driver"]}""").RootElement);
        Assert.NotNull(patch);
        Assert.True(patch.PhoneSpecified);
        Assert.Null(patch.Phone);
        Assert.Null(patch.DisplayName);
        Assert.Equal([BusinessRole.Driver], patch.Roles!.Value.ToArray());
        Assert.Null(IdentityEndpoints.ParsePatch(JsonDocument.Parse("""{"version":"2"}""").RootElement));
        Assert.Null(IdentityEndpoints.ParsePatch(JsonDocument.Parse("""{"roles":["Owner"]}""").RootElement));
        Assert.Null(IdentityEndpoints.ParsePatch(JsonDocument.Parse("[]").RootElement));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://api.test", true)]
    [InlineData("https://evil.example", false)]
    public void OriginMustMatchTheApplication(string? origin, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("api.test");
        if (origin is not null)
        {
            context.Request.Headers.Origin = origin;
        }

        Assert.Equal(expected, IdentityEndpoints.IsAllowedOrigin(context, new IdentityWebOptions()));
        Assert.Equal(origin is null,
            IdentityEndpoints.IsAllowedOrigin(context, new IdentityWebOptions { AllowedOrigins = ["https://app.test"] }));
    }

    [Fact]
    public void SigningKeyMustBeLongEnough()
    {
        Assert.Throws<InvalidOperationException>(() => new JwtOptions { SigningKey = Convert.ToBase64String(new byte[16]) }
            .CreateKey());
        Assert.Throws<InvalidOperationException>(() => new JwtOptions { SigningKey = "not base64!" }.CreateKey());
        Assert.Throws<InvalidOperationException>(() => new IdentitySettings
        {
            AccessTokenLifetime = TimeSpan.FromHours(2)
        }.Validate());
    }

    [Fact]
    public void MailLinksCarryTheEscapedToken()
    {
        var id = Guid.CreateVersion7();
        string body = SmtpIdentityMailer.Body(new(IdentityMailKind.ConfirmEmail, "a@b.test", "Анна", id, "a+b/c="),
            "https://app.test");
        Assert.Contains($"https://app.test/verify-email?userId={id:D}&token=a%2Bb%2Fc%3D", body, StringComparison.Ordinal);
    }
}
