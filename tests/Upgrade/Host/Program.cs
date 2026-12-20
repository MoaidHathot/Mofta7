using System.Reflection;
using Mofta7;

var directory = args.Single();
int count = 0;
foreach (var name in new[] { "Mofta7.Http", "Mofta7.Policies", "Mofta7.Coordination", "Mofta7.Inbox" })
{
    var forwarder = Assembly.Load(name);
    var types = forwarder.GetForwardedTypes();
    var target = name == "Mofta7.Http" ? typeof(TokenSource).Assembly : typeof(Mofta7Builder).Assembly;
    var baseline = File.ReadAllLines(Path.Combine(directory, name + ".types"));
    if (forwarder.GetExportedTypes().Length != 0 || types.Any(t => t.Assembly != target) ||
        !baseline.SequenceEqual(types.Select(t => t.FullName).Order(StringComparer.Ordinal)))
        throw new InvalidOperationException($"Incomplete 0.2.0 type forwarding for {name}");
    count += types.Length;
}
await LegacyConsumer.ExerciseAsync(directory, Guid.Parse(File.ReadAllText(Path.Combine(directory, "grant"))));
Console.WriteLine($"Upgrade passed: {count} forwarded types, unchanged 0.2.0 binary, grant, audit, mode and revocation.");
