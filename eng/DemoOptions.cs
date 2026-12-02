internal static class DemoOptions
{
    internal const string Usage = "Usage (Windows): dotnet eng\\demo.cs [--test | --capture OUTPUT.png | --scenario signed-out|offline|current|update-error]";

    internal static bool Valid(string[] args) => args is [] or ["--test"] or ["--capture", _] or
        ["--scenario", "signed-out" or "offline" or "current" or "update-error"];
}
