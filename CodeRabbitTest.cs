using System;
using System.Collections.Generic;

public static class CodeRabbitTest
{
    public static double Average(List<int> numbers)
    {
        int sum = 0;
        foreach (int n in numbers)
        {
            sum += n;
        }
        return sum / numbers.Count;
    }
}
