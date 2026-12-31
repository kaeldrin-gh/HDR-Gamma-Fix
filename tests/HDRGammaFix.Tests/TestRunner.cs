using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace HDRGammaFix.Tests
{
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class FactAttribute : Attribute { }

    internal sealed class AssertionException : Exception
    {
        public AssertionException(string message) : base(message) { }
    }

    internal static class Assert
    {
        public static void True(bool condition, string? message = null)
        {
            if (!condition)
            {
                throw new AssertionException(message ?? "Expected condition to be true.");
            }
        }

        public static void False(bool condition, string? message = null)
        {
            if (condition)
            {
                throw new AssertionException(message ?? "Expected condition to be false.");
            }
        }

        public static void Equal<T>(T expected, T actual, string? message = null)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new AssertionException(message ?? $"Expected <{expected}>, got <{actual}>.");
            }
        }

        public static void InRange(double value, double min, double max, string? message = null)
        {
            if (!double.IsFinite(value) || value < min || value > max)
            {
                throw new AssertionException(message ?? $"Expected {value} to be in [{min}, {max}].");
            }
        }

        public static void Near(double expected, double actual, double tolerance, string? message = null)
        {
            if (!double.IsFinite(actual) || Math.Abs(expected - actual) > tolerance)
            {
                throw new AssertionException(message ?? $"Expected {expected} ± {tolerance}, got {actual}.");
            }
        }

        public static void Null(object? value, string? message = null)
        {
            if (value != null)
            {
                throw new AssertionException(message ?? $"Expected null, got <{value}>.");
            }
        }

        public static T NotNull<T>(T? value, string? message = null) where T : class
        {
            if (value == null)
            {
                throw new AssertionException(message ?? "Expected non-null value.");
            }
            return value;
        }
    }

    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            string? filter = args.Length > 0 ? args[0] : null;
            var testMethods = Assembly.GetExecutingAssembly()
                .GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract)
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                    .Where(m => m.GetCustomAttribute<FactAttribute>() != null)
                    .OrderBy(m => m.Name, StringComparer.Ordinal))
                .ToList();

            int passed = 0, failed = 0;
            foreach (var method in testMethods)
            {
                string fullName = $"{method.DeclaringType!.Name}.{method.Name}";
                if (filter != null && !fullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    object? instance = method.IsStatic ? null : Activator.CreateInstance(method.DeclaringType!);
                    method.Invoke(instance, null);
                    passed++;
                    Console.WriteLine($"  PASS  {fullName}");
                }
                catch (TargetInvocationException ex)
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {fullName}: {ex.InnerException?.Message ?? ex.Message}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {fullName}: {ex.Message}");
                }
            }

            Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
            return failed == 0 ? 0 : 1;
        }
    }
}
