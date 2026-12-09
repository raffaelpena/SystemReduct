using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SystemReduct.Tests
{
    public enum TestKind
    {
        Behavior,
        Characterization,
        Regression
    }

    public class AssertionException : Exception
    {
        public AssertionException(string message) : base(message) { }
    }

    public class TestSkippedException : Exception
    {
        public TestSkippedException(string reason) : base(reason) { }
    }

    public static class Assert
    {
        public static void True(bool condition, string message)
        {
            if (!condition) throw new AssertionException(message ?? "Expected true, got false.");
        }

        public static void False(bool condition, string message)
        {
            if (condition) throw new AssertionException(message ?? "Expected false, got true.");
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                string detail = string.Format("Expected <{0}>, actual <{1}>.", expected, actual);
                throw new AssertionException(string.IsNullOrEmpty(message) ? detail : message + " (" + detail + ")");
            }
        }

        public static void NotNull(object value, string message)
        {
            if (value == null) throw new AssertionException(message ?? "Expected non-null value.");
        }

        public static void Null(object value, string message)
        {
            if (value != null) throw new AssertionException(message ?? "Expected null value.");
        }

        public static void Contains(string substring, string actual, string message)
        {
            if (actual == null || actual.IndexOf(substring, StringComparison.Ordinal) < 0)
            {
                string detail = string.Format("Expected '{0}' to contain '{1}'.", actual, substring);
                throw new AssertionException(string.IsNullOrEmpty(message) ? detail : message + " (" + detail + ")");
            }
        }

        public static TException Throws<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException ex)
            {
                return ex;
            }
            catch (Exception other)
            {
                throw new AssertionException(string.Format(
                    "{0} (Expected {1}, got {2}: {3})",
                    message ?? "Unexpected exception type.",
                    typeof(TException).Name,
                    other.GetType().Name,
                    other.Message));
            }

            throw new AssertionException(string.Format(
                "{0} (Expected {1}, but no exception was thrown.)",
                message ?? "Expected exception was not thrown.",
                typeof(TException).Name));
        }
    }

    public class TestCase
    {
        public string Suite { get; set; }
        public string Name { get; set; }
        public TestKind Kind { get; set; }
        public Action Body { get; set; }
        public string SkipReason { get; set; }
    }

    public class TestRegistry
    {
        private readonly List<TestCase> _cases = new List<TestCase>();

        public void AddBehavior(string suite, string name, Action body)
        {
            Add(suite, name, TestKind.Behavior, body, null);
        }

        public void AddCharacterization(string suite, string name, Action body)
        {
            Add(suite, name, TestKind.Characterization, body, null);
        }

        public void AddRegression(string suite, string name, Action body)
        {
            Add(suite, name, TestKind.Regression, body, null);
        }

        public void AddPendingRegression(string suite, string name, string reason)
        {
            Add(suite, name, TestKind.Regression, null, reason);
        }

        private void Add(string suite, string name, TestKind kind, Action body, string skipReason)
        {
            TestCase tc = new TestCase();
            tc.Suite = suite;
            tc.Name = name;
            tc.Kind = kind;
            tc.Body = body;
            tc.SkipReason = skipReason;
            _cases.Add(tc);
        }

        public List<TestCase> Cases
        {
            get { return _cases; }
        }
    }

    public static class TestProgram
    {
        [STAThread]
        public static int Main(string[] args)
        {
            string filter = null;
            string exePath = null;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--filter", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        filter = args[++i];
                    }
                    else if (string.Equals(args[i], "--exe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        exePath = args[++i];
                    }
                }
            }

            TestRegistry registry = new TestRegistry();
            ConfigServiceTests.Register(registry);
            ProcessProtectionTests.Register(registry);
            CpuMemoryHardeningTests.Register(registry);
            RuleEngineTests.Register(registry);
            DiskCleanupSecurityTests.Register(registry);
            StartupServiceSecurityTests.Register(registry);
            ThemeCultureTests.Register(registry);
            StaticAnalysisTests.Register(registry, exePath);

            int passedBehavior = 0;
            int passedCharacterization = 0;
            int passedRegression = 0;
            int skippedEnv = 0;
            int skippedPending = 0;
            int failed = 0;

            Stopwatch totalSw = Stopwatch.StartNew();
            Console.WriteLine("======================================================================");
            Console.WriteLine(" SystemReduct Test Suite (.NET Framework 4.8 / C# 5 — Sem side-effects)");
            Console.WriteLine("======================================================================");

            foreach (TestCase tc in registry.Cases)
            {
                string fullName = tc.Suite + "." + tc.Name;
                if (!string.IsNullOrEmpty(filter) &&
                    fullName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                string kindTag = FormatKind(tc.Kind);

                if (!string.IsNullOrEmpty(tc.SkipReason))
                {
                    skippedPending++;
                    Console.WriteLine(string.Format("[SKIP] [{0}] {1} -- {2}", kindTag, fullName, tc.SkipReason));
                    continue;
                }

                Stopwatch sw = Stopwatch.StartNew();
                try
                {
                    tc.Body();
                    sw.Stop();
                    if (tc.Kind == TestKind.Behavior) passedBehavior++;
                    else if (tc.Kind == TestKind.Characterization) passedCharacterization++;
                    else passedRegression++;

                    Console.WriteLine(string.Format("[PASS] [{0}] {1} ({2} ms)", kindTag, fullName, sw.ElapsedMilliseconds));
                }
                catch (TestSkippedException skipEx)
                {
                    sw.Stop();
                    skippedEnv++;
                    Console.WriteLine(string.Format("[SKIP] [{0}] {1} -- {2}", kindTag, fullName, skipEx.Message));
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    failed++;
                    Console.WriteLine(string.Format("[FAIL] [{0}] {1} ({2} ms)", kindTag, fullName, sw.ElapsedMilliseconds));
                    Console.WriteLine("       " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            totalSw.Stop();
            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine(string.Format(
                "Resumo ({0} ms): PASS Behavior={1} | PASS Characterization={2} | PASS Regression={3} | SKIP Env={4} | SKIP Pending={5} | FAIL={6}",
                totalSw.ElapsedMilliseconds, passedBehavior, passedCharacterization, passedRegression, skippedEnv, skippedPending, failed));
            Console.WriteLine("----------------------------------------------------------------------");

            return failed == 0 ? 0 : 1;
        }

        private static string FormatKind(TestKind kind)
        {
            if (kind == TestKind.Behavior) return "BEHAVIOR        ";
            if (kind == TestKind.Characterization) return "CHARACTERIZATION";
            return "REGRESSION      ";
        }
    }
}
