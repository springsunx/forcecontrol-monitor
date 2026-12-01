using System;
using System.Linq;
using Sample = ForceControlReader.TraceSample;

internal static class HistoryAlignmentTests
{
    private static Sample At(int milliseconds, double value)
    {
        return new Sample { Time = new DateTime(2026, 1, 1).AddMilliseconds(milliseconds), Value = value };
    }

    private static int Main()
    {
        var markers = new[] { At(7000, 0), At(1000, 0), At(4000, 2), At(4000, 0), At(9001, 2) };
        var trace = new[] {
            At(9002, 8), At(9000, 7), At(3999, 5), At(3100, 4), At(3000, 3),
            At(1250, 2), At(1000, 1), At(999, 0), At(4000, 6), At(7000, 9),
        };
        var accepted = ForceControlReader.SamplesWithNormalStatus(trace, markers, 0).Select(sample => sample.Value).ToArray();
        if (!accepted.SequenceEqual(new double[] { 1, 2, 3, 9, 7 }))
        {
            Console.Error.WriteLine("Unexpected status alignment: " + String.Join(", ", accepted));
            return 1;
        }
        if (ForceControlReader.SamplesWithNormalStatus(trace, new Sample[0], 0).Any())
        {
            Console.Error.WriteLine("Measurements without a status marker must be rejected");
            return 1;
        }
        Console.WriteLine("History status alignment passed");
        return 0;
    }
}
