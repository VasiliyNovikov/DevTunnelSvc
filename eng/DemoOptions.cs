internal static class DemoOptions
{
    internal const string Usage = "Usage (Windows): dotnet eng\\demo.cs [--test | --capture OUTPUT.png | --scenario signed-out|offline|current|update-error | --viewers LOOPBACK]";

    internal static bool Valid(string[] args) => args is [] or ["--test"] or ["--capture", _] or
        ["--scenario", "signed-out" or "offline" or "current" or "update-error"] ||
        args is ["--viewers", var value, .. var capture] && capture is [] or ["--capture", _] && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && uri.UserInfo.Length == 0;
}
