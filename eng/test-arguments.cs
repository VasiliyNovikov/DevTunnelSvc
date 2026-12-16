#!/usr/bin/env dotnet
#:property PublishAot=false
#:include ArgumentNames.cs
#:package Microsoft.CodeAnalysis.CSharp
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

var tree = CSharpSyntaxTree.ParseText("""
    sealed record Route(bool Host, int TunnelPort, int LocalPort)
    {
        static void Select(bool? host) { }
        static Route Copy(Route map, bool host)
        {
            Select(host: false);
            Select((true));
            System.Console.WriteLine(false);
            _ = new Route(host, map.TunnelPort, map.LocalPort);
            return new(false, map.LocalPort, LocalPort: 3000);
        }
    }
    """, path: "Routes.cs");
var references = new[] { typeof(object).Assembly, typeof(Console).Assembly, System.Reflection.Assembly.Load("System.Runtime") }
    .Select(a => MetadataReference.CreateFromFile(a.Location));
var compilation = CSharpCompilation.Create("DevTunnelSvc.Sample", [tree], references, new(OutputKind.DynamicallyLinkedLibrary));
if (compilation.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
    throw new InvalidDataException(error.ToString());
var diagnostics = ArgumentNames.Check(compilation.GetSemanticModel(tree)).ToArray();
if (diagnostics.Length != 3 || !diagnostics[0].Contains("'host:'", StringComparison.Ordinal) ||
    !diagnostics[1].Contains("'Host:'", StringComparison.Ordinal) || !diagnostics[2].Contains("'TunnelPort:'", StringComparison.Ordinal))
    throw new InvalidDataException($"Expected names for two literals and one swapped port: {string.Join(Environment.NewLine, diagnostics)}");
