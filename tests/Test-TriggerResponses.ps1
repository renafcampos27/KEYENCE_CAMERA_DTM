param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
if ([IntPtr]::Size -ne 4) { throw 'Expected x86 process.' }

# Use typed CLR arguments, not PSObject wrappers, when invoking VB.NET methods.
Add-Type -TypeDefinition @'
using System;
using System.Reflection;
using System.Runtime.Serialization;

public static class TriggerResponseTests
{
    static object Invoke(Type form, object instance, string method, string value)
    {
        return form.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)
                   .Invoke(instance, new object[] { value });
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run(string assemblyPath)
    {
        var asm = Assembly.LoadFrom(assemblyPath);
        var form = asm.GetType("FirstStepApp.Form1", true);
        // Classification/normalization methods are pure and need no WinForms initialization.
        var instance = FormatterServices.GetUninitializedObject(form);
        string dtm = "*381296585*06-L5-101226-1343";
        string[] input = { "OK", "4F4B", "", "ER", "4552", "NG", "ERROR", "4552524F52",
                           dtm, "ER,LON,01", "ER,LOFF,01", "unexpected", "OK,BUSYSTAT,none",
                           "ER,UNKNOWN,abcdefghijklmnopqrstuvwxyz" };
        string[] expected = { "Success", "Success", "NoResponse", "ExplicitFailure",
                              "ExplicitFailure", "ExplicitFailure", "ReadResult", "ReadResult",
                              "ReadResult", "ExplicitFailure", "ExplicitFailure",
                              "UnexpectedResponse", "UnexpectedResponse", "UnexpectedResponse" };
        for (int i = 0; i < input.Length; i++)
            Check(Invoke(form, instance, "ClassifyCommandResponse", input[i]).ToString() == expected[i],
                  "Response classification mismatch at case " + i);
        string normalized = (string)Invoke(form, instance, "NormalizeReaderData", dtm + "\r\n\0");
        Check(normalized == dtm, "Trailing delimiters not stripped");
        string joined = (string)Invoke(form, instance, "NormalizeReaderData", dtm + "\r\n" + dtm);
        Check(joined.Contains("\r\n"), "Two frames joined by normalization");
        Check(!(bool)Invoke(form, instance, "IsValidDtm", joined), "Combined frames accepted");
        Check((bool)Invoke(form, instance, "IsValidDtm", dtm), "Observed production DTM rejected");
        Console.WriteLine("PASS: 14 response cases and 4 normalization/validation checks.");
    }
}
'@
[TriggerResponseTests]::Run($AssemblyPath)
