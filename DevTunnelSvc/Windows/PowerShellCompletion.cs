using System.CommandLine;

namespace DevTunnelSvc.Platform;

internal static class PowerShellCompletion
{
    private const string Module = "DevTunnelSvc.Completion";

    internal static Command Command()
    {
        var shell = CompletionScript.Command("powershell", Script);
        shell.Aliases.Add("pwsh");
        return new Command("completion", "Print the PowerShell tab-completion script.") { shell };
    }

    internal static void Install(string documents)
    {
        if (!Path.IsPathFullyQualified(documents))
            throw new InvalidOperationException("PowerShell completion installation requires a per-user Documents directory.");
        foreach (var edition in new[] { "WindowsPowerShell", "PowerShell" })
            CompletionScript.Install(Path.Combine(documents, edition, "Modules", Module), Module + ".psm1", Script);
    }

    private const string Script = """
        Register-ArgumentCompleter -Native -CommandName devtunnelsvc, devtunnelsvc.exe -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            $line = 'devtunnelsvc '
            foreach ($element in ($commandAst.CommandElements | Select-Object -Skip 1)) {
                if ($element.Extent.EndOffset -ge $cursorPosition) { break }
                $token = $element.Extent.Text
                if ($element -is [System.Management.Automation.Language.StringConstantExpressionAst]) { $token = $element.Value }
                # Only literal CLI words affect the grammar; never evaluate expressions or expand @files on Tab.
                if ($token -notmatch '\A[\w./:=?-]+\z') { $token = '_' }
                $line += $token + ' '
            }
            $cli = Get-Command devtunnelsvc.exe -CommandType Application -TotalCount 1 -ErrorAction Stop
            & $cli "[suggest:$($line.Length)]" $line | ForEach-Object {
                if ($_ -and $_.StartsWith([string]$wordToComplete, [StringComparison]::OrdinalIgnoreCase)) {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
                }
            }
        }
        """;
}
