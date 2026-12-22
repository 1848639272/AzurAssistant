using System.Numerics;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// 与 Python round(x, ndigits) 一致的十进制舍入：按 double 的精确二进制值四舍六入五成双。
/// C# 的 Math.Round 会先乘 10^n 再取整，3.8500000000000000888 这种值会被当成恰好一半而舍错方向。
/// </summary>
public static class GachaRound
{
    public static double Round(double value, int digits)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value == 0) return value;
        var bits = BitConverter.DoubleToInt64Bits(value);
        var negative = bits < 0;
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0xFFFFFFFFFFFFFL;
        if (exponent == 0) exponent = 1;
        else mantissa |= 1L << 52;
        // value = mantissa * 2^(exponent - 1075)
        var power = exponent - 1075;
        var numerator = new BigInteger(mantissa) * BigInteger.Pow(5, digits);
        var shift = power + digits;
        BigInteger scaled;
        if (shift >= 0)
        {
            scaled = numerator << shift;
        }
        else
        {
            var divisor = BigInteger.One << -shift;
            var quotient = BigInteger.DivRem(numerator, divisor, out var remainder);
            var comparison = (remainder << 1).CompareTo(divisor);
            if (comparison > 0 || (comparison == 0 && !quotient.IsEven)) quotient += BigInteger.One;
            scaled = quotient;
        }
        var result = (double)scaled / Math.Pow(10, digits);
        return negative ? -result : result;
    }
}
