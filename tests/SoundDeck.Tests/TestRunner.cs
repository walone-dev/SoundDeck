using System;
using System.Collections.Generic;

namespace SoundDeck.Tests
{
    public static class TestRunner
    {
        private static int _passed;
        private static int _failed;

        public static void RunTest(string name, Action body)
        {
            try
            {
                body();
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("[FAIL] " + name + " -> " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        public static void AssertTrue(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        public static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new InvalidOperationException(string.Format("{0} (expected: {1}, actual: {2})", message, expected, actual));
            }
        }

        public static int Summary()
        {
            Console.WriteLine(string.Format("Total passed: {0}, failed: {1}", _passed, _failed));
            return _failed == 0 ? 0 : 1;
        }
    }
}
