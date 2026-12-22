using Acre.Administration;
using System.ComponentModel.DataAnnotations;
using System.Net;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>The networks allowed to reach the console and the reverse proxies whose X-Forwarded-For Acre believes.</summary>
[Requires(ConsoleRole.Admin)]
public sealed class AccessModel(AcreDb db, AccessSettings settings, NetworkAccess access) : AdminPage
{
    [BindProperty]
    public AccessForm Input { get; set; } = new();

    /// <summary>The TCP peer of this request.</summary>
    public IPAddress? Connection { get; private set; }
    /// <summary>The address Acre treats as this browser's, after trusted proxies.</summary>
    public IPAddress? Client { get; private set; }
    /// <summary>Whether the client address came from X-Forwarded-For.</summary>
    public bool Forwarded { get; private set; }
    /// <summary>The request carries X-Forwarded-For from a peer that is not a trusted proxy, so Acre ignores it.</summary>
    public bool UntrustedHeader { get; private set; }
    public bool Ignored => access.Ignored;
    public bool Restricted => access.AdminNetworks.Count > 0;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var stored = await db.Settings.AsNoTracking().Select(s => new { s.AdminNetworks, s.TrustedProxies }).SingleAsync(ct);
        Input = new AccessForm { AdminNetworks = stored.AdminNetworks, TrustedProxies = stored.TrustedProxies };
        return Show();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return Show();
        try
        {
            var origin = HttpContext.Features.Get<ClientOrigin>();
            var changed = await settings.SaveAsync(Input.AdminNetworks, Input.TrustedProxies, origin?.Connection ?? HttpContext.Connection.RemoteIpAddress,
                Request.Headers[ClientAddress.ForwardedFor], Actor, ct);
            Tell(changed ? "notice.access-saved" : "notice.no-changes");
            return RedirectToPage();
        }
        catch (UserError error)
        {
            Error(error);
            return Show();
        }
    }

    private IActionResult Show()
    {
        var origin = HttpContext.Features.Get<ClientOrigin>();
        Connection = origin?.Connection is { } connection ? NetworkList.Plain(connection) : null;
        Client = origin?.Client;
        Forwarded = origin?.Forwarded == true;
        UntrustedHeader = !Forwarded && Request.Headers.ContainsKey(ClientAddress.ForwardedFor);
        return Page();
    }

    public sealed class AccessForm
    {
        [StringLength(NetworkList.MaxLength, ErrorMessage = "val.length"), Display(Name = "field.admin-networks")]
        public string? AdminNetworks { get; set; }

        [StringLength(NetworkList.MaxLength, ErrorMessage = "val.length"), Display(Name = "field.trusted-proxies")]
        public string? TrustedProxies { get; set; }
    }
}
