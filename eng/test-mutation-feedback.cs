#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include MutationShards.cs
#:include MutationTarget.cs
#:include MutationFeedback.cs
using System.Text.Json;

const string path = "DevTunnelSvc/Core/Service/Mapping.cs";
var target = new MutationTarget("Core");
var changes = new Dictionary<string, int[]>(StringComparer.Ordinal) { [path] = [7, 8, 20] };
var report = JsonElement.Parse("""
    {"projectRoot":"C:\\src\\Core","files":{
      "C:\\src\\Core\\Service\\Mapping.cs":{"source":"fixture\r\n","mutants":[
        {"id":"1","mutatorName":"block","status":"Survived","location":{"start":{"line":6,"column":1},"end":{"line":9,"column":1}}},
        {"id":"2","mutatorName":"string","status":"NoCoverage","location":{"start":{"line":20,"column":2},"end":{"line":20,"column":5}}},
        {"status":"Survived","location":{"start":{"line":5,"column":1},"end":{"line":7,"column":1}}},
        {"status":"Killed"},{"status":"Timeout"},{"status":"Ignored"}
      ]},
      "Other/Mapping.cs":{"mutants":[{"status":"NoCoverage"}]}
    }}
    """);
var findings = MutationFeedback.Find(report, target, changes, _ => "fixture\n").ToArray();
if (findings is not [{ Line: 7, Id: "1", Status: "Survived", Report: "Core" }, { Line: 20, Id: "2", Status: "NoCoverage" }])
    throw new InvalidDataException("Match each relevant mutant once on its first changed line, not an adjacent line or same-named file.");
var relative = JsonElement.Parse("""
    {"files":{"Service/Mapping.cs":{"source":"fixture","mutants":[
      {"id":"3","mutatorName":"condition","status":"Survived","location":{"start":{"line":8,"column":2},"end":{"line":8,"column":4}}}
    ]}}}
    """);
if (MutationFeedback.Find(relative, target, changes, _ => "fixture").Single().File != path ||
    MutationFeedback.EscapePath("a%,b:\r\n") != "a%25%2Cb%3A%0D%0A")
    throw new InvalidDataException("Project-relative paths must resolve and annotation properties must be escaped.");
try
{
    _ = MutationFeedback.Find(relative, target, changes, _ => "new content").ToArray();
    throw new InvalidOperationException("A stale report cannot identify affected lines.");
}
catch (InvalidDataException ex) when (ex.Message.Contains(path, StringComparison.Ordinal)) { }
