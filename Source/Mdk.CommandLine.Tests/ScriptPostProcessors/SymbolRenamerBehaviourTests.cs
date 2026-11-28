using System.Reflection;
using Mdk.CommandLine.IngameScript.Pack.DefaultProcessors;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace MDK.CommandLine.Tests.ScriptPostProcessors;

/// <summary>
///     Runs each program before and after SymbolRenamer and requires the same result. The cases cover every rule that
///     decides how a namespace-qualified local type is shortened, and the cases where shortening it would change the
///     result.
/// </summary>
[TestFixture]
public class SymbolRenamerBehaviourTests
{
    static readonly CSharpParseOptions CSharp6 = new(LanguageVersion.CSharp6);

    const string Helpers =
        """
            public class Walk { public WalkStep GetEnumerator() { return new WalkStep(); } }
        public class WalkStep { int n; public bool MoveNext() { return n++ < 2; } public int Current { get { return n; } } }
        public class WalkBase { public virtual WalkStep GetEnumerator() { return new WalkStep(); } }
        public class WalkMore : WalkBase { public override WalkStep GetEnumerator() { var s = new WalkStep(); s.MoveNext(); return s; } }
        public class Bag : System.Collections.IEnumerable
        {
            public string Items = "";
            public void Add(int x) { Items += x; }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return null; }
        }
        public class Box
        {
            public int V;
            public Box Where(System.Func<int, bool> f) { return f(V) ? this : new Box { V = -1 }; }
            public Box Select(System.Func<int, int> f) { return new Box { V = f(V) }; }
        }
        public class Later { public LaterAwaiter GetAwaiter() { return new LaterAwaiter(); } }
        public class LaterAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted { get { return true; } }
            public string GetResult() { return "w"; }
            public void OnCompleted(System.Action continuation) { continuation(); }
        }
        static async System.Threading.Tasks.Task<string> AwaitLater() { return await new Program.Later(); }
        static string Helper() { return "h"; }
            static void SetOut(out object o) { o = 7; }
            static Program.RBase MakeR() { return new Program.RDerived(); }
            static Program.Item MakeItem() { return new Program.Item(); }

            public class Base { public virtual string M() { return "B"; } public string N() { return "BN"; } }
            public class Derived : Base { public override string M() { return "D"; } public new string N() { return "DN"; } }

            public interface IFace { string F(); string P { get; } string this[int i] { get; } event System.Action E; }
            public class Impl : IFace
            {
                public string F() { return "I"; }
                public string P { get { return "IP"; } }
                public string this[int i] { get { return "I" + i; } }
                public event System.Action E;
                public void Raise() { if (E != null) E(); }
            }

            public interface IEx { string X(); }
            public class ExImpl : IEx { string IEx.X() { return "ex"; } }

            public interface IR { string F(); }
            public class RBase : IR { public string F() { return "RB"; } }
            public class RDerived : RBase, IR { public new string F() { return "RD"; } }
            public sealed class RSealed : IR { public string F() { return "RS"; } }

            public class Item { public string Name = "item"; }

            public class Src { }
            public class Sub : Src { }
            public class Sub2 : Src { }
            public class Target
            {
                public string V;
                public static implicit operator Target(Src s) { return new Target { V = "src" }; }
                public static implicit operator Target(Sub s) { return new Target { V = "sub" }; }
            }

            public class Odd : System.Collections.Generic.IEnumerable<int>
            {
                public System.Collections.Generic.IEnumerator<int> GetEnumerator() { yield return 1; }
                System.Collections.Generic.IEnumerator<int> System.Collections.Generic.IEnumerable<int>.GetEnumerator() { yield return 2; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { yield return 3; }
            }
        """;

    static readonly (string Label, string Body)[] Cases =
    [
        ("exact local", "System.Text.StringBuilder a = new System.Text.StringBuilder(\"s\"); r += a;"),
        ("exact for", "for (System.Int32 i = 0; i < 2; i++) r += i;"),
        ("exact foreach", "foreach (System.String s in new System.Collections.Generic.List<string> { \"a\", \"b\" }) r += s;"),
        ("exact using", "using (System.IO.StringReader a = new System.IO.StringReader(\"u\")) r += a.ReadToEnd();"),
        ("exact generic", "System.Collections.Generic.List<int> a = new System.Collections.Generic.List<int> { 1 }; r += a.Count;"),
        ("exact source type", "Program.Item a = new Program.Item(); r += a.Name;"),
        ("exact from call", "Program.Item a = Program.MakeItem(); r += a.Name;"),
        ("no type: null", "System.Text.StringBuilder a = null; r += a == null;"),
        ("no type: lambda", "System.Action a = () => { }; a(); r += \"l\";"),
        ("no type: method group", "System.Func<string> a = Helper; r += a();"),
        ("const enum", "const System.Globalization.NumberStyles a = System.Globalization.NumberStyles.Float; r += a;"),
        ("const kw", "const System.Int32 a = 3; r += a;"),
        ("multi kw", "System.Int32 a = 1, b = 2; r += a + b;"),
        ("multi class", "System.Text.StringBuilder a = new System.Text.StringBuilder(\"x\"), b = a; r += b;"),
        ("no init kw", "System.Int32 a; a = 4; r += a;"),
        ("for multi kw", "for (System.Int32 i = 0, j = 1; i < 1; i++) r += i + j;"),
        ("kw all types", "System.Char c; System.SByte sb; System.Byte b; System.Int16 s; System.UInt16 us; System.UInt32 ui; System.Int64 l; System.UInt64 ul; System.Single f; System.Double d; System.Decimal m; System.Boolean bo; System.String st; System.Object o; c = 'c'; sb = 1; b = 2; s = 3; us = 4; ui = 5; l = 6; ul = 7; f = 8; d = 9; m = 10; bo = true; st = \"s\"; o = \"o\"; r += c + \"\" + sb + b + s + us + ui + l + ul + f + d + m + bo + st + o;"),
        ("kw null object", "System.Object a = null; r += a == null;"),
        ("var exact bool", "System.Boolean a = true; r += a;"),
        ("var: unused", "System.Object a = 1; r += \"x\";"),
        ("var: override", "System.Object a = new System.Text.StringBuilder(\"y\"); r += a.ToString();"),
        ("var: interface method+property", "System.Collections.Generic.ICollection<int> a = new System.Collections.Generic.List<int>(); a.Add(1); r += a.Count;"),
        ("var: interface indexer", "System.Collections.Generic.IList<int> a = new System.Collections.Generic.List<int> { 7 }; r += a[0];"),
        ("var: readonly list", "System.Collections.Generic.IReadOnlyList<int> a = new System.Collections.Generic.List<int> { 8 }; r += a[0] + a.Count;"),
        ("var: source override", "Program.Base a = new Program.Derived(); r += a.M();"),
        ("var: source interface", "Program.IFace a = new Program.Impl(); r += a.F() + a.P + a[1];"),
        ("var: source event", "Program.IFace a = new Program.Impl(); a.E += () => r += \"e\"; ((Program.Impl)a).Raise();"),
        ("var: sealed interface", "Program.IR a = new Program.RSealed(); r += a.F();"),
        ("var: struct interface", "System.IFormattable a = 1.5; r += a.ToString(\"F1\", System.Globalization.CultureInfo.InvariantCulture);"),
        ("var: lambda capture", "System.Object a = \"x\"; System.Func<string> f = () => a.ToString(); r += f();"),
        ("var: chain", "System.Object a = \"x\"; System.Object b = a; r += b.ToString();"),
        ("var: coalesce", "System.Object a = \"x\"; r += (a ?? \"y\");"),
        ("var: using interface", "using (System.IDisposable a = new System.IO.StringReader(\"x\")) r += \"u\";"),
        ("var: same user conversion", "Program.Src a = new Program.Sub2(); Program.Target t = a; r += t.V;"),
        ("keep old-broken: hiding", "Program.Base a = new Program.Derived(); r += a.N();"),
        ("keep old-broken: explicit impl", "Program.IEx a = new Program.ExImpl(); r += a.X();"),
        ("keep old-broken: reimplemented interface", "Program.IR a = Program.MakeR(); r += a.F();"),
        ("keep old-broken: reimplemented interface, new", "Program.IR a = new Program.RDerived(); r += a.F();"),
        ("keep old-broken: user conversion", "Program.Src a = new Program.Sub(); Program.Target t = a; r += t.V;"),
        ("text: format", "System.Object a = 5; r += string.Format(\"{0}\", a);"),
        ("text: concat string", "System.Object a = \"x\"; r += \"v\" + a;"),
        ("text: concat int", "System.Object a = 5; r += \"v\" + a;"),
        ("text: builder", "System.Object a = 5; r += new System.Text.StringBuilder().Append(a).Append('|').AppendFormat(\"{0}\", a).Insert(0, a);"),
        ("text: string.Concat", "System.Object a = 'c'; r += string.Concat(a, a);"),
        ("text: interpolation", "System.Object a = 5; r += $\"{a}\";"),
        ("keep old-broken: char array", "System.Object a = new char[] { 'h', 'i' }; r += new System.Text.StringBuilder().Append(a);"),
        ("keep old-broken: sequence concat", "System.Object a = new System.Collections.Generic.List<string> { \"p\", \"q\" }; r += string.Concat(a);"),
        ("keep old-broken: boxing identity", "System.Object a = 1; r += object.ReferenceEquals(a, a);"),
        ("keep old-broken: boxing stored", "System.Object a = 1; var l = new System.Collections.Generic.List<object>(); l.Add(a); l.Add(a); r += object.ReferenceEquals(l[0], l[1]);"),
        ("keep old-broken: reference ==", "System.Object a = new string('x', 1); r += a == \"x\";"),
        ("keep old-broken: long math", "System.Int64 a = 2000000000; r += a + a;"),
        ("keep old-broken: double math", "System.Double a = 1; r += a / 2;"),
        ("keep old-broken: chain ==", "System.Object a = new string('x', 1); System.Object b = a; r += b == \"x\";"),
        ("keep old-broken: reassign", "System.Object a = 1; a = \"x\"; r += a;"),
        ("keep old-broken: foreach cast", "foreach (System.Text.StringBuilder a in new System.Collections.Generic.List<object> { new System.Text.StringBuilder(\"c\") }) r += a.Append(\"!\");"),
        ("keep old-broken: foreach numeric", "foreach (System.Int64 x in new int[] { 2000000000 }) r += x + x;"),
        ("keep old-broken: custom enumerator", "System.Collections.Generic.IEnumerable<int> a = new Program.Odd(); foreach (var x in a) r += x;"),
        ("keep old-broken: generic type argument", "System.Object a = \"x\"; r += (System.Linq.Enumerable.Repeat(a, 1) is System.Collections.Generic.IEnumerable<string>);"),
        ("keep old-broken: ternary", "System.Object a = \"x\"; r += (true ? a : 1);"),
        ("keep old-broken: out", "System.Object a = \"x\"; Program.SetOut(out a); r += a;"),
        ("foreach: list", "System.Collections.Generic.IEnumerable<int> a = new System.Collections.Generic.List<int> { 1, 2 }; foreach (var x in a) r += x;"),
        ("foreach: array", "System.Collections.Generic.IEnumerable<int> a = new int[] { 3, 4 }; foreach (var x in a) r += x;"),
        ("foreach: keys", "System.Collections.Generic.IEnumerable<string> a = new System.Collections.Generic.Dictionary<string, int> { { \"k\", 1 } }.Keys; foreach (var x in a) r += x;"),
        ("foreach: non-generic", "System.Collections.IEnumerable a = new System.Collections.Generic.List<int> { 5 }; foreach (var x in a) r += x;"),
        ("foreach: object element", "foreach (System.Object o in new System.Collections.Generic.List<string> { \"a\" }) r += o;"),
        ("foreach: interface element", "foreach (System.IFormattable f in new double[] { 1.5 }) r += f.ToString(\"F1\", System.Globalization.CultureInfo.InvariantCulture);"),
        ("query", "System.Collections.Generic.IEnumerable<int> a = new System.Collections.Generic.List<int> { 1, 2 }; var q = from x in a where x > 1 select x; foreach (var y in q) r += y;"),
        ("generic count", "System.Object a = \"x\"; r += System.Linq.Enumerable.Count(System.Linq.Enumerable.Repeat(a, 2));"),
        ("equals string", "System.Object a = \"x\"; r += a.Equals(\"x\");"),
        ("equals int", "System.Object a = 5; r += a.Equals(5);"),
        ("compareto int", "System.IComparable a = 5; r += a.CompareTo(3);"),
        ("gethashcode", "System.Object a = \"x\"; r += a.GetHashCode() == \"x\".GetHashCode();"),
        ("preserved region", "#region mdk preserve\\nSystem.Object a = 1; r += a;\\n#endregion"),
        ("var: exact chain", "System.IDisposable a = new System.IO.StringReader(\"x\"); var b = a; b.Dispose(); r += \"d\";"),
        ("var: += object", "System.Object a = 1; r += a;"),
        ("keep old-broken: reimplemented foreach", "foreach (Program.IR a in new Program.RBase[] { new Program.RDerived() }) r += a.F();"),
        ("keep old-broken: written later", "Program.IR a = new Program.RBase(); a = Program.MakeR(); r += a.F();"),
        ("var: sealed foreach", "foreach (Program.IR a in new Program.RSealed[] { new Program.RSealed() }) r += a.F();"),
        ("var: conditional access", "Program.IFace a = new Program.Impl(); r += a?.F();"),
        ("var: event remove", "Program.IFace a = new Program.Impl(); System.Action h = () => r += \"x\"; a.E += h; a.E -= h; ((Program.Impl)a).Raise(); r += \"-\";"),
        ("var: method group sealed", "Program.IR a = new Program.RSealed(); System.Func<string> f = a.F; r += f();"),
        ("keep old-broken: method group reimplemented", "Program.IR a = Program.MakeR(); System.Func<string> f = a.F; r += f();"),
        ("var: indexer set", "System.Collections.Generic.IList<int> a = new System.Collections.Generic.List<int> { 1 }; a[0] = 9; r += a[0];"),
        ("var: is check", "System.Object a = \"x\"; r += (a is string);"),
        ("var: as cast", "System.Object a = new System.Text.StringBuilder(\"q\"); var b = a as System.Text.StringBuilder; r += b;"),
        ("var: GetType", "System.Object a = \"x\"; r += a.GetType().Name;"),
        ("keep: increment long", "System.Int64 a = 2147483647; a++; r += a;"),
        ("foreach finds GetEnumerator by name", "foreach (var x in new Program.Odd()) r += x;"),
        ("foreach finds MoveNext and Current by name", "foreach (var x in new Program.Walk()) r += x;"),
        ("foreach finds an override of GetEnumerator by name", "foreach (var x in new Program.WalkMore()) r += x;"),
        ("collection initializer finds Add by name", "var b = new Program.Bag { 1, 2 }; r += b.Items;"),
        ("await finds GetAwaiter, IsCompleted and GetResult by name", "r += Program.AwaitLater().Result;"),
        ("query syntax finds Where and Select by name", "var q = from x in new Program.Box { V = 3 } where x > 1 select x * 2; r += q.V;"),
    ];

    static IEnumerable<TestCaseData> CaseData() => Cases.Select(c => new TestCaseData(c.Body).SetArgDisplayNames(c.Label));

    [TestCaseSource(nameof(CaseData))]
    public async Task ProcessAsync_WhenAProgramIsRenamed_ItGivesTheSameResult(string body)
    {
        var code = "using System.Linq;\nclass Program\n{\n    string Run()\n    {\n        string r = \"\";\n" + body.Replace("\\n", "\n") + "\n        return r;\n    }\n" + Helpers + "\n}\n";
        var references = References();
        var original = Run(code, references);
        Assert.That(original, Does.StartWith("OK "), "The original program must run.");

        var context = SymbolRenamerTests.CreateContext();
        var document = new AdhocWorkspace().AddProject("P", LanguageNames.CSharp).WithParseOptions(CSharp6).AddMetadataReferences(references).AddDocument("D", code);
        document = await new RegionAnnotator().ProcessAsync(document, context);
        document = await new SymbolProtectionAnnotator().ProcessAsync(document, context);
        var renamed = (await (await new SymbolRenamer().ProcessAsync(document, context)).GetSyntaxRootAsync())!.ToFullString();

        Assert.That(Run(renamed, references), Is.EqualTo(original), renamed);
    }

    static MetadataReference[] References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();

    /// <summary>
    ///     Compiles the program as C# 6, as scripts are, and runs its first method: "OK " and the result, or "ERR " and
    ///     the error ids.
    /// </summary>
    static string Run(string code, MetadataReference[] references)
    {
        var tree = CSharpSyntaxTree.ParseText(code, CSharp6);
        var compilation = CSharpCompilation.Create("P" + Guid.NewGuid().ToString("N"), [tree], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
            return "ERR " + string.Join(",", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct());
        var root = tree.GetRoot();
        var type = Assembly.Load(stream.ToArray()).GetType(root.DescendantNodes().OfType<ClassDeclarationSyntax>().First().Identifier.ValueText)!;
        var method = type.GetMethod(root.DescendantNodes().OfType<MethodDeclarationSyntax>().First().Identifier.ValueText, BindingFlags.Instance | BindingFlags.NonPublic)!;
        return "OK " + (string)method.Invoke(Activator.CreateInstance(type, true), null)!;
    }
}
