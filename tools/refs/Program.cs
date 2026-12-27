// Makes the reference assemblies in "refs", so that the mod can be built without the game (GitHub, Docker).
// They contain only the names and signatures the mod uses: no code, no game files.
// Needed again after a game update or when the mod uses something new:
//
//   dotnet run --project tools/refs -p:GameDir="copy of the game with BepInEx" -- "copy of the game with BepInEx" src/Mod refs
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

string game = args[0], source = args[1], output = args[2];
var words = Directory.GetFiles(source, "*.cs", SearchOption.AllDirectories).SelectMany(f => Regex.Matches(File.ReadAllText(f), @"[A-Za-z_]\w*").Select(m => m.Value)).ToHashSet();
words.UnionWith(new[] { "GetEnumerator", "MoveNext", "Current", "Dispose", "Add", "Deconstruct", "GetAwaiter" }); // used without being named

var resolver = new DefaultAssemblyResolver();
foreach (var d in resolver.GetSearchDirectories()) resolver.RemoveSearchDirectory(d);
foreach (var d in new[] { "BepInEx/interop", "BepInEx/core", "dotnet" }) resolver.AddSearchDirectory(Path.Combine(game, d));
var modules = Directory.GetFiles(Path.Combine(game, "BepInEx/interop"), "*.dll")
    .Select(f => ModuleDefinition.ReadModule(f, new ReaderParameters { AssemblyResolver = resolver, InMemory = true })).ToDictionary(m => m.Assembly.Name.Name);
// Types have to be the same objects everywhere, so references are looked up in these modules first.
var index = modules.Values.SelectMany(m => m.GetTypes()).GroupBy(t => t.Module.Assembly.Name.Name + "|" + t.FullName).ToDictionary(g => g.Key, g => g.First());

var types = new HashSet<TypeDefinition>();
var members = new HashSet<IMemberDefinition>();
var queue = new Queue<TypeDefinition>();

void Need(TypeReference? t)
{
    switch (t)
    {
        case null or GenericParameter: return;
        case GenericInstanceType g: foreach (var a in g.GenericArguments) Need(a); Need(g.ElementType); return;
        case IModifierType m: Need(m.ModifierType); Need(m.ElementType); return;
        case TypeSpecification s: Need(s.ElementType); return;
    }
    var scope = t.Scope is AssemblyNameReference r ? r.Name : t.Module.Assembly.Name.Name;
    if (!index.TryGetValue(scope + "|" + t.FullName, out var d) || !types.Add(d)) return;
    queue.Enqueue(d);
}

void NeedMethod(MethodDefinition m)
{
    if (!members.Add(m)) return;
    Need(m.ReturnType);
    foreach (var p in m.Parameters) Need(p.ParameterType);
    foreach (var c in m.GenericParameters.SelectMany(p => p.Constraints)) Need(c.ConstraintType);
}

static bool Open(MethodDefinition m) => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly;

foreach (var t in index.Values)
{
    var name = Regex.Replace(t.Name, "`.*", "");
    if (words.Contains(name) && (t.IsPublic || t.IsNestedPublic)) Need(t);
    if (t is { IsAbstract: true, IsSealed: true } && t.Methods.Any(m => words.Contains(m.Name) && m.HasCustomAttributes && m.CustomAttributes.Any(a => a.AttributeType.Name == "ExtensionAttribute"))) Need(t);
}
while (queue.TryDequeue(out var t))
{
    Need(t.BaseType);
    Need(t.DeclaringType);
    foreach (var i in t.Interfaces) Need(i.InterfaceType);
    foreach (var c in t.GenericParameters.SelectMany(p => p.Constraints)) Need(c.ConstraintType);
    bool whole = t.BaseType?.Name == "MulticastDelegate";
    foreach (var f in t.Fields.Where(f => t.IsValueType && !f.IsStatic || t.IsEnum || (f.IsPublic || f.IsFamily) && words.Contains(f.Name))) { members.Add(f); Need(f.FieldType); }
    foreach (var m in t.Methods.Where(m => Open(m) && !m.IsGetter && !m.IsSetter && (whole || m.IsConstructor && !m.IsStatic || m.Name.StartsWith("op_") || words.Contains(m.Name) || m.Name is "Invoke"))) NeedMethod(m);
    foreach (var p in t.Properties.Where(p => words.Contains(p.Name) || p.Name == "Item"))
    {
        members.Add(p);
        Need(p.PropertyType);
        foreach (var m in new[] { p.GetMethod, p.SetMethod }) if (m != null && Open(m)) NeedMethod(m);
    }
}

Directory.CreateDirectory(output);
foreach (var f in Directory.GetFiles(output, "*.dll")) File.Delete(f);
static void Bare(ICustomAttributeProvider p)
{
    if (!p.HasCustomAttributes) return;
    foreach (var a in p.CustomAttributes.ToArray()) if (a.AttributeType.Name is not ("ExtensionAttribute" or "DefaultMemberAttribute" or "ParamArrayAttribute" or "IsReadOnlyAttribute" or "IsByRefLikeAttribute" or "FlagsAttribute")) p.CustomAttributes.Remove(a);
}
void Strip(Mono.Collections.Generic.Collection<TypeDefinition> list)
{
    foreach (var t in list.ToArray())
    {
        if (!types.Contains(t)) { if (t.Name != "<Module>") list.Remove(t); continue; }
        Bare(t);
        t.Events.Clear();
        foreach (var f in t.Fields.ToArray()) if (members.Contains(f)) { Bare(f); f.InitialValue = Array.Empty<byte>(); } else t.Fields.Remove(f);
        foreach (var p in t.Properties.ToArray())
        {
            if (!members.Contains(p)) { t.Properties.Remove(p); continue; }
            Bare(p);
            if (p.GetMethod != null && !members.Contains(p.GetMethod)) p.GetMethod = null;
            if (p.SetMethod != null && !members.Contains(p.SetMethod)) p.SetMethod = null;
        }
        foreach (var m in t.Methods.ToArray())
        {
            if (!members.Contains(m)) { t.Methods.Remove(m); continue; }
            Bare(m);
            Bare(m.MethodReturnType);
            foreach (var p in m.Parameters) Bare(p);
            m.Overrides.Clear();
            if (!m.HasBody) continue;
            m.Body = new MethodBody(m);
            m.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            m.Body.Instructions.Add(Instruction.Create(OpCodes.Throw));
        }
        Strip(t.NestedTypes);
    }
}
long size = 0;
foreach (var (name, m) in modules)
{
    if (!m.GetTypes().Any(types.Contains)) continue;
    m.Resources.Clear();
    Bare(m);
    Bare(m.Assembly);
    Strip(m.Types);
    var file = Path.Combine(output, name + ".dll");
    m.Write(file, new WriterParameters { DeterministicMvid = true });
    size += new FileInfo(file).Length;
}
Console.WriteLine($"{Directory.GetFiles(output).Length} files, {size / 1024} KB, {types.Count} types, {members.Count} members");
