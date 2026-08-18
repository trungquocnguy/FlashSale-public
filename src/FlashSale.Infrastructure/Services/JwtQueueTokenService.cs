using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace FlashSale.Infrastructure.Services;

/// <summary>
/// Phát/verify <c>queueToken</c> — JWT ngắn hạn mang đúng ba claim <c>qt_user</c> /
/// <c>qt_campaign</c> / <c>qt_enq</c> (task 7.1, <c>Implementing.md:4226-4300</c>).
///
/// <para>
/// <b>Token này KHÔNG phải access token.</b> Nó không mang <c>sub</c>/<c>nameidentifier</c>,
/// nên JwtBearer pipeline sẽ validate signature thành công rồi trả về một principal mà
/// handler không đọc được userId từ đó. Đó chính là lý do endpoint SSE phải
/// <c>AllowAnonymous()</c> và tự gọi <see cref="TryValidate"/> (design.md Decision 6).
/// Capability của token hẹp có chủ đích: quyền đọc vị trí hàng chờ của MỘT campaign,
/// sống 30 phút — vì SSE buộc phải đưa token qua query string, nơi proxy hay log lại.
/// </para>
/// </summary>
public class JwtQueueTokenService : IQueueTokenService
{
    /// <summary>Claim mang userId.</summary>
    public const string UserClaim = "qt_user";

    /// <summary>Claim mang campaignId — handler dùng để từ chối token phát cho campaign khác.</summary>
    public const string CampaignClaim = "qt_campaign";

    /// <summary>Claim mang thời điểm enqueue (unix seconds).</summary>
    public const string EnqueuedAtClaim = "qt_enq";

    /// <summary>Lifetime của token (task 7.1). Bằng queue timeout, không dài hơn.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private readonly SymmetricSecurityKey _key;
    private readonly string _issuer;
    private readonly string _audience;

    // Handler là thread-safe cho việc write/validate token và tạo mới mỗi lần gọi thì tốn
    // vô ích trên hot path (mỗi enqueue phát một token).
    private readonly JwtSecurityTokenHandler _handler = new();

    public JwtQueueTokenService(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        string secret = configuration["Jwt:Secret"]
            ?? throw new InvalidOperationException("Jwt:Secret is not configured");

        _key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));

        // Fail sớm thay vì default "flashsale" như manual: issuer/audience mà lệch giữa Api
        // (phát) và SseService (verify) sẽ làm MỌI reconnect trả 401, và mặc định âm thầm
        // biến một lỗi config thành một lỗi runtime khó truy. Cả hai service đều đã có key
        // này trong config (Api: appsettings.json; SseService: appsettings.json của nó).
        _issuer = configuration["Jwt:Issuer"]
            ?? throw new InvalidOperationException("Jwt:Issuer is not configured");
        _audience = configuration["Jwt:Audience"]
            ?? throw new InvalidOperationException("Jwt:Audience is not configured");
    }

    /// <inheritdoc />
    public string Issue(Guid userId, Guid campaignId, DateTimeOffset enqueuedAt)
    {
        var claims = new[]
        {
            new Claim(UserClaim, userId.ToString()),
            new Claim(CampaignClaim, campaignId.ToString()),
            new Claim(EnqueuedAtClaim, enqueuedAt.ToUnixTimeSeconds().ToString())
        };

        var credentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: claims,
            expires: DateTime.UtcNow.Add(Lifetime),
            signingCredentials: credentials);

        return _handler.WriteToken(token);
    }

    /// <inheritdoc />
    public QueueTokenClaims? TryValidate(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            var principal = _handler.ValidateToken(
                token,
                new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = _issuer,
                    ValidAudience = _audience,
                    IssuerSigningKey = _key,
                    ClockSkew = TimeSpan.Zero
                },
                out _);

            // TryParse + null check thay vì `FindFirst(...)!.Value` + Parse của manual.
            // Manual dựa vào catch để bắt NullReferenceException/FormatException; ở đây một
            // token thiếu claim là input KHÔNG hợp lệ chứ không phải exception, và
            // dereference `!` trên claim thiếu là chính xác cái NRE mà analyzer sẽ bắt.
            string? user = principal.FindFirst(UserClaim)?.Value;
            string? campaign = principal.FindFirst(CampaignClaim)?.Value;
            string? enqueued = principal.FindFirst(EnqueuedAtClaim)?.Value;

            if (!Guid.TryParse(user, out var userId)
                || !Guid.TryParse(campaign, out var campaignId)
                || !long.TryParse(enqueued, out long enqueuedUnix))
            {
                return null;
            }

            return new QueueTokenClaims(
                userId,
                campaignId,
                DateTimeOffset.FromUnixTimeSeconds(enqueuedUnix));
        }
        catch (Exception)
        {
            // Hợp đồng của IQueueTokenService: null cho MỌI lỗi (signature sai, hết hạn,
            // rác, thiếu claim). Caller là edge của một request ẩn danh — nó chỉ cần biết
            // "không hợp lệ", và một exception rơi ra đây sẽ thành 500 thay vì 401.
            return null;
        }
    }
}
