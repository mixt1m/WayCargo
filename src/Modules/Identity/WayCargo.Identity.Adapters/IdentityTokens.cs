using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using System.Text;

using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;

namespace WayCargo.Identity.Infrastructure;

public sealed class JwtOptions
{
    public string Issuer { get; set; } = "waycargo";
    public string Audience { get; set; } = "waycargo-api";
    // Base64 of at least 32 random bytes, from the secret store or environment.
    public string SigningKey { get; set; } = string.Empty;

    public SymmetricSecurityKey CreateKey()
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(SigningKey);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("Identity:Jwt:SigningKey must be Base64.", exception);
        }

        return bytes.Length >= 32
            ? new SymmetricSecurityKey(bytes)
            : throw new InvalidOperationException("Identity:Jwt:SigningKey must hold at least 32 bytes.");
    }

    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = Audience,
        IssuerSigningKey = CreateKey(),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        RequireExpirationTime = true,
        RequireSignedTokens = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = IdentityClaims.Subject,
        RoleClaimType = IdentityClaims.Role
    };
}

internal sealed class JwtAccessTokenIssuer(JwtOptions options, IdentitySettings settings) : IAccessTokenIssuer
{
    private readonly SigningCredentials _credentials = new(options.CreateKey(), SecurityAlgorithms.HmacSha256);
    private readonly JsonWebTokenHandler _handler = new();

    public AccessToken Issue(UserAccount user, IReadOnlyCollection<BusinessRole> roles, DateTimeOffset now)
    {
        var expires = now + settings.AccessTokenLifetime;
        var claims = new List<Claim>
        {
            new(IdentityClaims.Subject, user.Id.ToString("D")),
            new(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString("N"))
        };
        claims.AddRange(roles.Select(role => new Claim(IdentityClaims.Role, role.ToString())));
        string token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            Subject = new ClaimsIdentity(claims),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = _credentials
        });
        return new(token, expires);
    }
}

public sealed class SmtpOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1025;
    public bool EnableSsl { get; set; }
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "WayCargo <no-reply@waycargo.test>";
    // Public URL of the web application that hosts /verify-email and /reset-password.
    public string PublicBaseUrl { get; set; } = "http://localhost:3000";
}

// Demo mail goes to the SMTP catcher from Compose. Tokens appear only in the mail body.
internal sealed class SmtpIdentityMailer(SmtpOptions options) : IIdentityMailer
{
    public async Task SendAsync(IdentityMail mail, CancellationToken ct)
    {
        using var message = new MailMessage(MailAddress(options.From), new MailAddress(mail.To, mail.DisplayName))
        {
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
            Subject = Subject(mail.Kind),
            Body = Body(mail, options.PublicBaseUrl.TrimEnd('/'))
        };
        using var client = new SmtpClient(options.Host, options.Port) { EnableSsl = options.EnableSsl };
        if (!string.IsNullOrEmpty(options.UserName))
        {
            client.Credentials = new NetworkCredential(options.UserName, options.Password);
        }

        await client.SendMailAsync(message, ct);
    }

    internal static string Subject(IdentityMailKind kind) => kind switch
    {
        IdentityMailKind.ConfirmEmail => "WayCargo: подтвердите адрес почты",
        IdentityMailKind.AlreadyRegistered => "WayCargo: попытка повторной регистрации",
        IdentityMailKind.ResetPassword => "WayCargo: сброс пароля",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string Body(IdentityMail mail, string baseUrl)
    {
        string Link(string path) => string.Create(CultureInfo.InvariantCulture,
            $"{baseUrl}/{path}?userId={mail.UserId:D}&token={Uri.EscapeDataString(mail.Token!)}");
        return mail.Kind switch
        {
            IdentityMailKind.ConfirmEmail =>
                $"Здравствуйте, {mail.DisplayName}!\n\nДля завершения регистрации откройте ссылку:\n{Link("verify-email")}\n",
            IdentityMailKind.AlreadyRegistered =>
                $"Здравствуйте, {mail.DisplayName}!\n\nКто-то попытался зарегистрироваться с вашим адресом. " +
                "Если это были вы, войдите или восстановите пароль.\n",
            IdentityMailKind.ResetPassword =>
                $"Здравствуйте, {mail.DisplayName}!\n\nДля нового пароля откройте ссылку:\n{Link("reset-password")}\n" +
                "Если вы не запрашивали сброс, ничего делать не нужно.\n",
            _ => throw new ArgumentOutOfRangeException(nameof(mail))
        };
    }

    private static MailAddress MailAddress(string value) => new(value);
}
