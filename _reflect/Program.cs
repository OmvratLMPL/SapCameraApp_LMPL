using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

class Program
{
    static string SaperaDll = @"C:\Program Files\Teledyne DALSA\Sapera\Components\NET\Bin\DALSA.SaperaLT.SapClassBasic.dll";
    static string OutPath = @"C:\Users\SBI\Desktop\SAPNEWAPP\SaperaApi.md";

    static int Main(string[] args)
    {
        try
        {
            var saperaDir = Path.GetDirectoryName(SaperaDll);
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            var desktopDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(runtimeDir)),
                "Microsoft.WindowsDesktop.App", Path.GetFileName(runtimeDir));

            var paths = new List<string>();
            paths.AddRange(Directory.GetFiles(runtimeDir, "*.dll"));
            if (Directory.Exists(desktopDir))
                paths.AddRange(Directory.GetFiles(desktopDir, "*.dll"));
            paths.AddRange(Directory.GetFiles(saperaDir, "*.dll"));

            var resolver = new PathAssemblyResolver(paths.Distinct());
            using var mlc = new MetadataLoadContext(resolver);
            var asm = mlc.LoadFromAssemblyPath(SaperaDll);

            var sb = new StringBuilder();
            sb.AppendLine($"# Sapera LT .NET API Surface");
            sb.AppendLine();
            sb.AppendLine($"- Assembly: `{asm.GetName().Name}` v{asm.GetName().Version}");
            sb.AppendLine($"- File: `{SaperaDll}`");
            sb.AppendLine($"- Reflected: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine();

            var allTypes = asm.GetTypes()
                .Where(t => t.IsPublic || t.IsNestedPublic)
                .OrderBy(t => t.FullName)
                .ToList();

            sb.AppendLine($"Total public types: {allTypes.Count}");
            sb.AppendLine();

            // Priority list — types we'll definitely call
            string[] priority = new[]
            {
                "SapManager",
                "SapLocation",
                "SapAcquisition",
                "SapAcqDevice",
                "SapBuffer",
                "SapBufferWithTrash",
                "SapTransfer",
                "SapAcqToBuf",
                "SapAcqDeviceToBuf",
                "SapView",
                "SapFlatField",
                "SapFeature",
                "SapLut",
                "SapFormat"
            };

            sb.AppendLine("## Type Index");
            sb.AppendLine();
            foreach (var t in allTypes)
            {
                string kind = t.IsEnum ? "enum" : t.IsInterface ? "interface" : t.IsValueType ? "struct" : (t.IsAbstract && t.IsSealed) ? "static class" : t.IsAbstract ? "abstract class" : "class";
                sb.AppendLine($"- `{kind} {t.FullName}`");
            }
            sb.AppendLine();

            sb.AppendLine("## Priority Types (deep dump)");
            sb.AppendLine();

            foreach (var name in priority)
            {
                var t = allTypes.FirstOrDefault(x => x.Name == name);
                if (t == null)
                {
                    sb.AppendLine($"### {name}");
                    sb.AppendLine($"**NOT FOUND**");
                    sb.AppendLine();
                    continue;
                }
                DumpType(sb, t, full: true);
            }

            sb.AppendLine("## All Enums");
            sb.AppendLine();
            foreach (var t in allTypes.Where(x => x.IsEnum))
            {
                DumpType(sb, t, full: true);
            }

            sb.AppendLine("## All Other Public Types (signatures only)");
            sb.AppendLine();
            var priSet = new HashSet<string>(priority);
            foreach (var t in allTypes.Where(x => !x.IsEnum && !priSet.Contains(x.Name)))
            {
                DumpType(sb, t, full: false);
            }

            File.WriteAllText(OutPath, sb.ToString());
            Console.WriteLine($"Wrote {OutPath}");
            Console.WriteLine($"Length: {sb.Length:N0} chars");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAILED: {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            if (ex is ReflectionTypeLoadException rtle)
            {
                foreach (var le in rtle.LoaderExceptions.Take(5))
                    Console.Error.WriteLine($"  Loader: {le?.Message}");
            }
            return 1;
        }
    }

    static void DumpType(StringBuilder sb, Type t, bool full)
    {
        string kind = t.IsEnum ? "enum" : t.IsInterface ? "interface" : t.IsValueType ? "struct" : (t.IsAbstract && t.IsSealed) ? "static class" : t.IsAbstract ? "abstract class" : "class";
        sb.AppendLine($"### `{kind} {t.FullName}`");
        if (t.BaseType != null && t.BaseType.Name != "Object" && t.BaseType.Name != "ValueType" && t.BaseType.Name != "Enum")
            sb.AppendLine($"  base: `{TypeName(t.BaseType)}`");
        var ifaces = t.GetInterfaces();
        if (ifaces.Length > 0)
            sb.AppendLine($"  impl: {string.Join(", ", ifaces.Select(i => "`" + TypeName(i) + "`"))}");
        sb.AppendLine();

        if (t.IsEnum)
        {
            var ut = t.GetEnumUnderlyingType();
            sb.AppendLine($"underlying: `{ut.Name}`");
            sb.AppendLine();
            sb.AppendLine("| Name | Value |");
            sb.AppendLine("|------|-------|");
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var raw = f.GetRawConstantValue();
                sb.AppendLine($"| {f.Name} | {raw} |");
            }
            sb.AppendLine();
            return;
        }

        // Nested types
        var nested = t.GetNestedTypes(BindingFlags.Public).OrderBy(n => n.Name).ToList();
        if (nested.Count > 0)
        {
            sb.AppendLine("**Nested types:**");
            foreach (var n in nested)
            {
                string nk = n.IsEnum ? "enum" : n.IsValueType ? "struct" : n.IsInterface ? "interface" : "class";
                sb.AppendLine($"- `{nk} {n.Name}`");
            }
            sb.AppendLine();
        }

        var flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        // Constants (literal fields) — important for Prm
        var consts = t.GetFields(flags).Where(f => f.IsLiteral).OrderBy(f => f.Name).ToList();
        if (consts.Count > 0)
        {
            sb.AppendLine($"**Constants ({consts.Count}):**");
            sb.AppendLine();
            sb.AppendLine("| Name | Type | Value |");
            sb.AppendLine("|------|------|-------|");
            foreach (var f in consts)
            {
                object raw = null;
                try { raw = f.GetRawConstantValue(); } catch { raw = "<err>"; }
                sb.AppendLine($"| {f.Name} | `{TypeName(f.FieldType)}` | `{raw}` |");
            }
            sb.AppendLine();
        }

        // Static + instance non-literal fields
        var fields = t.GetFields(flags).Where(f => !f.IsLiteral).OrderBy(f => f.Name).ToList();
        if (fields.Count > 0 && full)
        {
            sb.AppendLine($"**Fields ({fields.Count}):**");
            sb.AppendLine();
            foreach (var f in fields)
            {
                string mods = (f.IsStatic ? "static " : "") + (f.IsInitOnly ? "readonly " : "");
                sb.AppendLine($"- `{mods}{TypeName(f.FieldType)} {f.Name}`");
            }
            sb.AppendLine();
        }

        // Constructors
        var ctors = t.GetConstructors(BindingFlags.Public | BindingFlags.Instance).ToList();
        if (ctors.Count > 0)
        {
            sb.AppendLine($"**Constructors ({ctors.Count}):**");
            sb.AppendLine();
            foreach (var c in ctors)
            {
                sb.AppendLine($"- `{t.Name}({Params(c.GetParameters())})`");
            }
            sb.AppendLine();
        }

        // Properties
        var props = t.GetProperties(flags).OrderBy(p => p.Name).ToList();
        if (props.Count > 0)
        {
            sb.AppendLine($"**Properties ({props.Count}):**");
            sb.AppendLine();
            sb.AppendLine("| Name | Type | Get | Set | Static |");
            sb.AppendLine("|------|------|-----|-----|--------|");
            foreach (var p in props)
            {
                var g = p.GetMethod;
                var s = p.SetMethod;
                bool isStatic = (g != null && g.IsStatic) || (s != null && s.IsStatic);
                sb.AppendLine($"| {p.Name} | `{TypeName(p.PropertyType)}` | {(g != null && g.IsPublic ? "Y" : "")} | {(s != null && s.IsPublic ? "Y" : "")} | {(isStatic ? "Y" : "")} |");
            }
            sb.AppendLine();
        }

        // Events
        var events = t.GetEvents(flags).OrderBy(e => e.Name).ToList();
        if (events.Count > 0)
        {
            sb.AppendLine($"**Events ({events.Count}):**");
            sb.AppendLine();
            foreach (var e in events)
                sb.AppendLine($"- `event {TypeName(e.EventHandlerType)} {e.Name}`");
            sb.AppendLine();
        }

        // Methods (skip property accessors / event add-remove)
        var methods = t.GetMethods(flags)
            .Where(m => !m.IsSpecialName)
            .OrderBy(m => m.Name).ThenBy(m => m.GetParameters().Length)
            .ToList();
        if (methods.Count > 0)
        {
            sb.AppendLine($"**Methods ({methods.Count}):**");
            sb.AppendLine();
            foreach (var m in methods)
            {
                string mods = (m.IsStatic ? "static " : "") + (m.IsVirtual && !m.IsFinal ? "virtual " : "");
                sb.AppendLine($"- `{mods}{TypeName(m.ReturnType)} {m.Name}({Params(m.GetParameters())})`");
            }
            sb.AppendLine();
        }
    }

    static string Params(ParameterInfo[] ps)
    {
        return string.Join(", ", ps.Select(p =>
        {
            string mod = p.IsOut ? "out " : p.ParameterType.IsByRef ? "ref " : "";
            string pt = TypeName(p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType);
            return $"{mod}{pt} {p.Name}";
        }));
    }

    static string TypeName(Type t)
    {
        if (t == null) return "?";
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition().Name;
            var idx = def.IndexOf('`');
            if (idx > 0) def = def.Substring(0, idx);
            return def + "<" + string.Join(",", t.GetGenericArguments().Select(TypeName)) + ">";
        }
        return t.Name;
    }
}
