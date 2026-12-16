import { dotnet } from './_framework/dotnet.js';

export async function run(ui) {
    const { runMain, getConfig, setModuleImports } = await dotnet.create();
    setModuleImports('terminal', {
        verify: ui.verify.bind(ui),
        failed: ui.failed,
        write: ui.write,
        ready: ui.ready,
        rows: () => ui.rows,
        cols: () => ui.cols
    });
    const exit = await runMain(getConfig().mainAssemblyName, [ui.url]);
    if (exit === 0) ui.closed();
    else ui.failed('The SSH client stopped unexpectedly.');
}
