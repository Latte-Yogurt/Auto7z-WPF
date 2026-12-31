using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

class Case
{
    public string Key; public string Val; public bool IsBool;
    public Case(string k, string v, bool b) { Key = k; Val = v; IsBool = b; }
}

class JsonRoundTripProbe
{
    // Independent lexical oracle for this flat, ASCII-keyed fixture. Consume
    // entire strings so an escaped quote/key inside a value cannot match.
    static bool HasToken(string json, string key, string expected)
    {
        const string member = @"\G\s*""(?<key>[a-zA-Z]+)""\s*:\s*(?<value>""(?:[^""\\]|\\.)*""|true|false|-?(?:0|[1-9][0-9]*))\s*(?<end>[,}])";
        var names = new HashSet<string>();
        var match = Regex.Match(json, @"\A\s*\{");
        var pattern = new Regex(member);
        bool found = false;
        while (match.Success)
        {
            match = pattern.Match(json, match.Index + match.Length);
            if (!match.Success || !names.Add(match.Groups["key"].Value)) return false;
            if (match.Groups["key"].Value == key) found = match.Groups["value"].Value == expected;
            if (match.Groups["end"].Value == "}")
                return found && json.Substring(match.Index + match.Length).Trim().Length == 0;
        }
        return false;
    }
    static int problems = 0;
    static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine((ok ? "  OK   " : "  !!   ") + name + (detail.Length > 0 ? "  --- " + detail : ""));
        if (!ok) problems++;
    }

    static int Main(string[] a)
    {
        if (a.Length != 1) { Console.WriteLine("usage: jsonrt.exe <Auto7z.exe>"); return 2; }
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e)
        {
            string simple = new AssemblyName(e.Name).Name;
            string p = Path.Combine(Path.GetDirectoryName(a[0]), simple + ".exe");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };
        Assembly asm = Assembly.LoadFrom(a[0]);
        // In-memory codec only. Publication is a ConfigService transaction, not a JSON operation.
        Type t = asm.GetType("Auto7z_WPF.Services.JsonConfig", true);
        const BindingFlags api = BindingFlags.Public | BindingFlags.Static;
        MethodInfo build = t.GetMethod("Build", api, null, new Type[] {
            typeof(IReadOnlyList<KeyValuePair<string, string>>), typeof(IReadOnlyList<bool>) }, null);
        MethodInfo parse = t.GetMethod("Parse", api, null, new Type[] { typeof(string) }, null);
        if (build == null || build.ReturnType != typeof(string)
            || parse == null || parse.ReturnType != typeof(Dictionary<string, string>))
        {
            Console.Error.WriteLine("!! Missing public JSON codec contract");
            return 1;
        }
        Check("no parallel JSON publishing API", t.GetMember("WriteFile", api | BindingFlags.Instance
            | BindingFlags.NonPublic).Length == 0, "");

        Console.WriteLine("=== Strict JSON grammar (configuration recovery gate) ===");
        foreach (string number in new[] { "0", "-0", "1", "-19", "0.25", "-12.50", "1e3", "1E+3", "-1.25e-3" })
        {
            var parsed = parse.Invoke(null, new object[] { "{\"n\":" + number + "}" }) as Dictionary<string, string>;
            Check("legal number " + number, parsed != null && parsed["n"] == number, "");
        }
        foreach (string number in new[] { "1e++", "+1", "01", "-01", "1.", "1e", "1e+", "1e-", ".1", "--1", "1+2", "1..2", "1ee2" })
            Check("reject malformed number " + number, parse.Invoke(null, new object[] { "{\"n\":" + number + "}" }) == null, "must enter recovery");
        foreach (string badJson in new[] { "{\"n\":1,}", "{\"n\":1, \r\n }", "{\"n\":1,,\"m\":2}" })
            Check("reject malformed object", parse.Invoke(null, new object[] { badJson }) == null, badJson);
        Check("empty object stays valid", parse.Invoke(null, new object[] { "{}" }) != null, "");

        Console.WriteLine("=== Build -> Parse round trip ===");
        List<Case> cases = new List<Case>();
        cases.Add(new Case("Plain", "hello", false));
        cases.Add(new Case("Chinese", "\u4e2d\u6587\u503c", false));
        cases.Add(new Case("Quote", "a\"b", false));
        cases.Add(new Case("Backslash", "C:\\path\\to\\file", false));
        cases.Add(new Case("Newline", "line1\nline2", false));
        cases.Add(new Case("Tab", "a\tb", false));
        cases.Add(new Case("Number", "2000", false));
        cases.Add(new Case("NegNumber", "-42", false));
        cases.Add(new Case("LeadingZero", "007", false));
        cases.Add(new Case("BoolTrue", "True", true));
        cases.Add(new Case("BoolFalse", "False", true));
        cases.Add(new Case("Empty", "", false));
        cases.Add(new Case("Spaces", "  padded  ", false));

        List<KeyValuePair<string, string>> entries = new List<KeyValuePair<string, string>>();
        List<bool> bools = new List<bool>();
        foreach (Case c in cases)
        {
            entries.Add(new KeyValuePair<string, string>(c.Key, c.Val));
            bools.Add(c.IsBool);
        }

        string json = (string)build.Invoke(null, new object[] { entries, bools });
        Console.WriteLine("--- generated JSON ---");
        Console.WriteLine(json);
        foreach (var sample in new[] { new Case("Number", "2000", false), new Case("NegNumber", "-42", false) })
        {
            string field = "\"" + sample.Key + "\":";
            Check(sample.Key + " stays unquoted", HasToken(json, sample.Key, sample.Val), "raw token");
            Check(sample.Key + " rejects quoted", !HasToken("{" + field + "\"" + sample.Val + "\"}", sample.Key, sample.Val), "");
            Check(sample.Key + " rejects duplicate", !HasToken("{" + field + sample.Val + "," + field + sample.Val + "}", sample.Key, sample.Val), "");
            Check(sample.Key + " rejects missing", !HasToken("{\"Other\":" + sample.Val + "}", sample.Key, sample.Val), "");
        }
        Check("leading zero remains text", HasToken(json, "LeadingZero", "\"007\""), "raw token");

        Check("bool tokens stay unquoted", HasToken(json, "BoolTrue", "true") && HasToken(json, "BoolFalse", "false"), "");
        Dictionary<string, string> back = parse.Invoke(null, new object[] { json }) as Dictionary<string, string>;
        Check("Parse can read back what Build wrote", back != null, "");

        if (back != null)
        {
            Check("exact key count", back.Count == cases.Count, "");
            foreach (Case c in cases)
            {
                string got;
                if (!back.TryGetValue(c.Key, out got)) got = "(missing)";
                if (c.IsBool)
                {
                    string expect = string.Equals(c.Val, "true", StringComparison.OrdinalIgnoreCase) ? "true" : "false";
                    Check("bool " + c.Key, string.Equals(got, expect, StringComparison.OrdinalIgnoreCase), "expect " + expect + " got " + got);
                }
                else if (c.Key == "Number" || c.Key == "NegNumber")
                {
                    Check("number " + c.Key + " round trip", got == c.Val, "expect " + c.Val + " got " + got);
                }
                else
                {
                    Check("string " + c.Key, got == c.Val, got == c.Val ? "" : "expect [" + c.Val + "] got [" + got + "]");
                }
            }
        }

        Console.WriteLine("");
        Console.WriteLine(problems == 0 ? "PASS" : "TOTAL PROBLEMS: " + problems);
        return problems == 0 ? 0 : 1;
    }
}
