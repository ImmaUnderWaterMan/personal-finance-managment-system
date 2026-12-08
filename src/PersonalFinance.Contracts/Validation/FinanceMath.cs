namespace PersonalFinance.Contracts.Validation;

public static class FinanceMath
{
    public static double Percentage(decimal part, decimal total) => Percentage((double)part, (double)total);

    public static double Percentage(double part, double total)
    {
        if (!double.IsFinite(part) || !double.IsFinite(total) || total <= 0) return 0;
        var result = part / total * 100d;
        return double.IsFinite(result) ? result : Math.CopySign(double.MaxValue, result);
    }
}
