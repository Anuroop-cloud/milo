// Tests.cs — a tiny dependency-free test runner. Built by native\test.cmd together with src\*.cs (entry point: Milo.Tests.Runner).
// Add a test: write a static void method in any tests\*.cs class and mark it [Test]. Fail with Assert.* (or any exception).
using System;
using System.Collections.Generic;
using System.Reflection;

namespace Milo.Tests
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class TestAttribute : Attribute { }

    public static class Assert
    {
        public static void True(bool cond, string what) { if (!cond) throw new Exception("expected true: " + what); }
        public static void False(bool cond, string what) { if (cond) throw new Exception("expected false: " + what); }
        public static void Equal(object expected, object actual, string what)
        {
            if (!Equals(expected, actual)) throw new Exception(what + ": expected <" + expected + "> but got <" + actual + ">");
        }
        public static void Throws(Action a, string what)
        {
            try { a(); } catch { return; }
            throw new Exception("expected an exception: " + what);
        }
    }

    public static class Runner
    {
        public static int Main()
        {
            var tests = new List<MethodInfo>();
            foreach (var t in typeof(Runner).Assembly.GetTypes())
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    if (m.GetCustomAttributes(typeof(TestAttribute), false).Length > 0 && m.GetParameters().Length == 0) tests.Add(m);
            tests.Sort((a, b) => string.Compare(a.DeclaringType.Name + "." + a.Name, b.DeclaringType.Name + "." + b.Name, StringComparison.Ordinal));

            int failed = 0;
            foreach (var m in tests)
            {
                string name = m.DeclaringType.Name + "." + m.Name;
                try { m.Invoke(null, null); Console.WriteLine("PASS " + name); }
                catch (Exception e)
                {
                    var inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                    failed++;
                    Console.WriteLine("FAIL " + name + ": " + inner.Message);
                }
            }
            Console.WriteLine();
            Console.WriteLine((tests.Count - failed) + " passed, " + failed + " failed, " + tests.Count + " total");
            return failed;
        }
    }
}
