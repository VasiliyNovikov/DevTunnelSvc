using System.CommandLine;

namespace DevTunnelSvc.Platform;

internal static class ShellCompletion
{
    internal static Command Command() => new Command("completion", "Print a tab-completion script for Bash, Zsh, or Fish.")
    {
        CompletionScript.Command("bash", Bash),
        CompletionScript.Command("zsh", Zsh),
        CompletionScript.Command("fish", Fish)
    };

    internal static void Install(string configDirectory, string dataDirectory)
    {
        CompletionScript.Install(Path.Combine(dataDirectory, "bash-completion", "completions"), "devtunnelsvc.bash", Bash);
        CompletionScript.Install(Path.Combine(dataDirectory, "zsh", "site-functions"), "_devtunnelsvc", Zsh);
        CompletionScript.Install(Path.Combine(configDirectory, "fish", "completions"), "devtunnelsvc.fish", Fish);
    }

    // Ask System.CommandLine for the next token after the completed words. The shell
    // matches the word at the cursor; words to its right don't affect the result.
    private const string Bash = """
        _devtunnelsvc() {
            local IFS=' '
            local line="devtunnelsvc ${COMP_WORDS[*]:1:COMP_CWORD-1} " candidate
            COMPREPLY=()
            while IFS= read -r candidate; do
                if [[ -n $candidate && $candidate == "$2"* ]]; then COMPREPLY+=("$candidate"); fi
            done < <(command devtunnelsvc "[suggest:${#line}]" "$line")
        }
        complete -F _devtunnelsvc devtunnelsvc
        """;

    private const string Zsh = """
        #compdef devtunnelsvc
        _devtunnelsvc() {
            local line="devtunnelsvc ${(j: :)words[2,CURRENT-1]} "
            local -a candidates
            candidates=("${(@f)$(command devtunnelsvc "[suggest:${#line}]" "$line")}")
            compadd -- "${(@)candidates:#}"
        }
        if [[ ${funcstack[1]} == _devtunnelsvc ]]; then
            _devtunnelsvc "$@"
        else
            compdef _devtunnelsvc devtunnelsvc
        fi
        """;

    private const string Fish = """
        function __devtunnelsvc_complete
            set -l words (commandline -opc)
            set -l line (string join -- ' ' devtunnelsvc $words[2..-1])' '
            command devtunnelsvc "[suggest:"(string length -- "$line")"]" "$line"
        end
        complete -c devtunnelsvc -f -a '(__devtunnelsvc_complete)'
        """;
}
