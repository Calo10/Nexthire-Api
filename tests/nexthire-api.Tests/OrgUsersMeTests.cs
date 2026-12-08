using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using nexthire_api.Controllers;
using nexthire_api.DTOs;
using nexthire_api.Services;
using Xunit;

namespace nexthire_api.Tests;

public class OrgUsersMeTests
{
    sealed class Svc(OrgUserDto? me) : IOrgUserService
    {
        public int Writes;
        public Task<OrgUserDto?> GetCurrentAsync(Guid o, Guid u, CancellationToken c = default) => Task.FromResult(me);
        public Task<IReadOnlyList<OrgUserDto>> ListAsync(Guid o, string r, CancellationToken c = default) => throw new NotSupportedException();
        public Task<OrgUserDto?> GetAsync(Guid o, Guid u, CancellationToken c = default) => throw new NotSupportedException();
        public Task<CreateOrgUserResponseDto> InviteAsync(Guid o, string r, CreateOrgUserRequestDto d, CancellationToken c = default) { Writes++; throw new NotSupportedException(); }
        public Task<OrgUserDto?> UpdateAsync(Guid o, Guid u, UpdateOrgUserRequestDto d, CancellationToken c = default) { Writes++; throw new NotSupportedException(); }
        public Task<bool> RemoveInvitedAsync(Guid o, string r, Guid u, string? t = null, CancellationToken c = default) { Writes++; throw new NotSupportedException(); }
    }

    static OrgUsersController Controller(IOrgUserService svc, bool signedIn = true)
    {
        var c = new OrgUsersController(svc, NullLogger<OrgUsersController>.Instance);
        var claims = signedIn ? new[] { new Claim("org_id", Guid.NewGuid().ToString()), new Claim("nexa_user_id", Guid.NewGuid().ToString()) } : Array.Empty<Claim>();
        c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "t")) } };
        return c;
    }

    [Fact]
    public async Task OrgThatNeverEnteredNextHire_Gets403WithMeaningfulState_AndNothingIsCreated()
    {
        var svc = new Svc(null);
        var r = await Controller(svc).Me(default);
        var obj = Assert.IsType<ObjectResult>(r.Result);
        Assert.Equal(403, obj.StatusCode);
        var json = System.Text.Json.JsonSerializer.Serialize(obj.Value);
        Assert.Contains("nexthire_membership_required", json);
        Assert.Contains("no_nexthire_membership", json);
        Assert.Equal(0, svc.Writes);
    }

    [Fact]
    public async Task ExistingNextHireUser_Gets200()
    {
        var me = (OrgUserDto)Activator.CreateInstance(typeof(OrgUserDto))!;
        var r = await Controller(new Svc(me)).Me(default);
        Assert.IsType<OkObjectResult>(r.Result);
    }

    [Fact]
    public async Task MissingClaims_Is401_NotConfusedWithNoMembership()
    {
        var r = await Controller(new Svc(null), signedIn: false).Me(default);
        Assert.IsType<UnauthorizedObjectResult>(r.Result);
    }
}
