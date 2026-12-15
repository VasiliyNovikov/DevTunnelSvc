using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DevTunnelSvc.Relay.Pages;

public sealed class KeysModel : DashboardModel
{
    private SshKeys Keys => HttpContext.RequestServices.GetRequiredService<SshKeys>();
    internal BrowserProfile Profile { get; private set; } = null!;
    internal ImportedKey[] Imports { get; private set; } = [];

    public IActionResult OnGet() => Load(Owner());

    public Task<IActionResult> OnPostAddAsync(string? label, string? import, CancellationToken ct) =>
        ChangeAsync(user => Keys.AddAsync(user, label, import, ct));

    public Task<IActionResult> OnPostRevokeAsync(Guid id) => ChangeAsync(user =>
    {
        Keys.Revoke(user, id);
        return Task.CompletedTask;
    });

    public Task<IActionResult> OnPostForgetAsync(string name, int port) => ChangeAsync(user =>
    {
        Keys.Forget(user, name, port);
        return Task.CompletedTask;
    });

    private long Owner()
    {
        if (Sites.Terminal is null) throw RelayError.Missing();
        return RequireOwner();
    }

    private PageResult Load(long user)
    {
        Profile = Profiles.Read(user);
        Imports = Keys.Available(user, Profile);
        return Page();
    }

    private async Task<IActionResult> ChangeAsync(Func<long, Task> change)
    {
        var user = Owner();
        try
        {
            await change(user);
            return RedirectToPage();
        }
        catch (RelayError error)
        {
            Display(error);
            return Load(user);
        }
    }
}
