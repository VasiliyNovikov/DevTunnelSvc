using Microsoft.AspNetCore.Mvc;

namespace DevTunnelSvc.Relay.Pages;

public sealed class KeysController : AccountController
{
    private SshKeys Keys => HttpContext.RequestServices.GetRequiredService<SshKeys>();

    [HttpGet("/keys")]
    public IActionResult List() => Load(Owner());

    private long Owner()
    {
        if (Sites.Terminal is null) throw RelayError.Missing();
        return RequireOwner();
    }

    private ContentResult Load(long user, RelayError? error = null, KeyInput? adding = null)
    {
        var document = Keys.Document(user);
        return Screen(document.Screen with { KeyLabel = adding?.Label, SelectedImport = adding?.Import }, error, document.KeyIds);
    }

    [HttpPost("/keys")]
    public async Task<IActionResult> Change([FromQuery] string handler, [FromForm] KeyInput input, CancellationToken ct)
    {
        var user = Owner();
        try
        {
            switch (handler)
            {
                case "Add": await Keys.AddAsync(user, input.Label, input.Import, ct); break;
                case "Revoke": Keys.Revoke(user, input.Id); break;
                case "Forget": Keys.Forget(user, input.Name, input.Port); break;
                default: return BadRequest();
            }
            return Redirect("/keys");
        }
        catch (RelayError error) { return Load(user, error, adding: handler == "Add" ? input : null); }
    }
}

public sealed record KeyInput(string? Label, string? Import, Guid Id, string Name, int Port);
