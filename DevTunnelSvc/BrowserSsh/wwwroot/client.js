import { dotnet } from './_framework/dotnet.js';

export async function run(surface, bindings, ...args) {
    const { runMain, getConfig, setModuleImports, getAssemblyExports } = await dotnet.create();
    setModuleImports('surface', bindings.tools ?? bindings);
    setModuleImports(surface, { ...bindings, origin: () => location.origin });
    const exit = await runMain(getConfig().mainAssemblyName, [surface, ...args]);
    if (exit !== 0) throw new Error('Browser UI stopped unexpectedly.');
    if (surface === 'terminal') {
        const api = await getAssemblyExports(getConfig().mainAssemblyName);
        return api.DevTunnelSvc.BrowserSsh.WebTerminal.RunAsync;
    }
}
