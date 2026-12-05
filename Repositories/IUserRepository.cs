using nexthire_api.DTOs;

namespace nexthire_api.Repositories;

public interface IUserRepository
{
    Task EnsureSchemaAsync();
    Task<IReadOnlyList<OrgUserDto>> ListByOrgAsync(Guid orgId);
    Task<OrgUserDto?> GetByIdAsync(Guid orgId, Guid userId);
    Task<OrgUserDto?> GetByEmailAsync(Guid orgId, string email);
    Task<OrgUserDto?> GetByNexaUserIdAsync(Guid orgId, Guid nexaUserId);
    /// <summary>Stores the expiry of the Nexa invitation behind a pending row (billing seat accounting).</summary>
    Task SetInviteExpiryAsync(Guid orgId, Guid userId, DateTimeOffset? expiresAt);
    /// <summary>True when the row is a pending invitation that has not expired (it holds a seat).</summary>
    Task<bool> HoldsPendingSeatAsync(Guid orgId, Guid userId);
    Task<Guid> UpsertPendingByEmailAsync(Guid orgId, string email, string? firstName, string? lastName, string? phone);
    Task<Guid> UpsertFromNexaMemberAsync(Guid orgId, Guid nexaUserId, string email, string? fullName);
    Task<OrgUserDto?> UpdateProfileAsync(Guid orgId, Guid userId, UpdateOrgUserRequestDto dto);
    Task<bool> DeleteFromOrgAsync(Guid orgId, Guid userId);
}
