namespace CalcDb.Values;

/// <summary>
/// Outcome status of a VBA/ACE financial calculation in <see cref="FinancialKernel"/>.
/// </summary>
public enum FinancialStatus : byte
{
    Ok = 0,
    InvalidProcedureCall = 5,
    Overflow = 6,
    DivisionByZero = 11,
}

/// <summary>
/// Bit-exact x64 SSE2 IEEE-754 <see cref="double"/> VBA/ACE financial functions (<c>FV</c>, <c>PV</c>, <c>Pmt</c>,
/// <c>IPmt</c>, <c>PPmt</c>, <c>NPer</c>, <c>Rate</c>, <c>DDB</c>, <c>SLN</c>, <c>SYD</c>) aligned with ACE 16 x64
/// and CalcVBA's algorithm shapes (<c>R-EXPR-1</c>, <c>EXPR-FN</c>;
/// <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c>,
/// <c>evidence/r-def-expr-sql/expr-financial-ppmt-ipmt-pmt</c>,
/// <c>evidence/r-expr-1/inv-number-conversion-financial</c>,
/// <c>evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb</c>).
/// </summary>
/// <remarks>
/// 64-bit ACE 16 executes these formulas in IEEE-754 <see cref="double"/> (SSE2), not x87 80-bit extended precision:
/// intermediate rounding in <see cref="double"/> with exact unfused evaluation order reproduces 100% of all retained
/// ACE 16 bit patterns across <c>r-q93</c>, <c>r-q84</c>, <c>r-expr-1</c>, and <c>r-def-expr-sql</c>.
/// </remarks>
public static class FinancialKernel
{
    private static double DueFlag(double due) => due != 0.0 ? 1.0 : 0.0;

    private static FinancialStatus FiniteResult(double value, out double result)
    {
        if (double.IsFinite(value))
        {
            result = value;
            return FinancialStatus.Ok;
        }
        result = 0.0;
        return FinancialStatus.InvalidProcedureCall;
    }

    private static double FvValue(double rate, double nper, double pmt, double pv, double dueFlag)
    {
        if (rate == 0.0)
        {
            return -(pv + pmt * nper);
        }
        double g = Math.Pow(1.0 + rate, nper);
        return -(pv * g) - pmt * (1.0 + rate * dueFlag) * (g - 1.0) / rate;
    }

    private static double PmtValue(double rate, double nper, double pv, double fv, double dueFlag)
    {
        if (rate == 0.0)
        {
            return -(pv + fv) / nper;
        }
        double g = Math.Pow(1.0 + rate, nper);
        return (-fv - pv * g) / ((1.0 + rate * dueFlag) * (g - 1.0)) * rate;
    }

    private static double IPmtValue(double rate, double per, double nper, double pv, double fv, double dueFlag)
    {
        if (dueFlag != 0.0 && per == 1.0)
        {
            return 0.0;
        }
        double pmt = PmtValue(rate, nper, pv, fv, dueFlag);
        // For annuity-due (type <> 0), payment 1 occurs immediately at t=0, shifting the initial principal to
        // (pv + pmt) and elapsing (per - 2) ordinary periods before period `per`. For ordinary annuities (type = 0),
        // (per - 1) periods elapse. At rate = 0, negative balance * 0.0 preserves IEEE -0.0 (r-q93 call 48[4].2).
        double balance = dueFlag != 0.0
            ? FvValue(rate, per - 2.0, pmt, pv + pmt, 0.0)
            : FvValue(rate, per - 1.0, pmt, pv, 0.0);
        return balance * rate;
    }

    public static FinancialStatus TryFv(double rate, double nper, double pmt, double pv, double due, out double result)
    {
        double dueFlag = DueFlag(due);
        return FiniteResult(FvValue(rate, nper, pmt, pv, dueFlag), out result);
    }

    public static FinancialStatus TryPv(double rate, double nper, double pmt, double fv, double due, out double result)
    {
        double dueFlag = DueFlag(due);
        if (rate == 0.0)
        {
            return FiniteResult(-(fv + pmt * nper), out result);
        }
        double g = Math.Pow(1.0 + rate, nper);
        if (g == 0.0)
        {
            result = 0.0;
            return FinancialStatus.DivisionByZero;
        }
        return FiniteResult(-(fv + pmt * (1.0 + rate * dueFlag) * (g - 1.0) / rate) / g, out result);
    }

    public static FinancialStatus TryPmt(double rate, double nper, double pv, double fv, double due, out double result)
    {
        if (nper == 0.0)
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        double dueFlag = DueFlag(due);
        result = PmtValue(rate, nper, pv, fv, dueFlag);
        return FinancialStatus.Ok;
    }

    public static FinancialStatus TryIPmt(double rate, double per, double nper, double pv, double fv, double due, out double result)
    {
        if (!(nper > 0.0 && per >= 1.0 && per <= nper))
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        double dueFlag = DueFlag(due);
        result = IPmtValue(rate, per, nper, pv, fv, dueFlag);
        return FinancialStatus.Ok;
    }

    public static FinancialStatus TryPPmt(double rate, double per, double nper, double pv, double fv, double due, out double result)
    {
        if (!(nper > 0.0 && per >= 1.0 && per <= nper))
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        double dueFlag = DueFlag(due);
        double payment = PmtValue(rate, nper, pv, fv, dueFlag);
        // Preserves ACE 16's -0.0 (PPmt(0.05/12, 1, 12, 0)) and -NaN (PPmt(1E-300, 1, 12, 10000))
        // per evidence/r-def-expr-sql/expr-financial-ppmt-ipmt-pmt (#99, #183).
        result = payment - IPmtValue(rate, per, nper, pv, fv, dueFlag);
        return FinancialStatus.Ok;
    }

    public static FinancialStatus TrySln(double cost, double salvage, double life, out double result)
    {
        if (life == 0.0)
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        double depreciation = (cost - salvage) / life;
        if (double.IsInfinity(depreciation))
        {
            result = 0.0;
            return FinancialStatus.Overflow;
        }
        return FiniteResult(depreciation, out result);
    }

    public static FinancialStatus TrySyd(double cost, double salvage, double life, double period, out double result)
    {
        if (!(salvage >= 0.0 && life > 0.0 && period > 0.0 && period <= life))
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        return FiniteResult((cost - salvage) * (life - period + 1.0) * 2.0 / (life * (life + 1.0)), out result);
    }

    public static FinancialStatus TryDdb(double cost, double salvage, double life, double period, double factor, out double result)
    {
        if (!(salvage >= 0.0 && period > 0.0 && period <= life && factor > 0.0) || double.IsNaN(cost))
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        if (cost <= 0.0)
        {
            result = 0.0;
            return FinancialStatus.Ok;
        }
        if (life < 2.0 || (life == 2.0 && period <= 1.0))
        {
            result = cost - salvage;
            return FinancialStatus.Ok;
        }
        if (life == 2.0)
        {
            result = 0.0;
            return FinancialStatus.Ok;
        }
        if (period <= 1.0)
        {
            result = Math.Min(cost * factor / life, cost - salvage);
            return FinancialStatus.Ok;
        }
        double rate = (life - factor) / life;
        double growth = Math.Pow(rate, period - 1.0);
        double end = Math.Pow(rate, period);
        if (!double.IsFinite(growth) || !double.IsFinite(end))
        {
            result = 0.0;
            return FinancialStatus.Overflow;
        }
        double payment = factor * cost / life * growth;
        double total = cost * (1.0 - end);
        if (!double.IsFinite(payment) || !double.IsFinite(total))
        {
            result = 0.0;
            return FinancialStatus.Overflow;
        }
        double excess = total - cost + salvage;
        double depreciation = payment - Math.Max(excess, 0.0);
        return FiniteResult(Math.Max(depreciation, 0.0), out result);
    }

    public static FinancialStatus TryNPer(double rate, double pmt, double pv, double fv, double due, out double result)
    {
        double dueFlag = DueFlag(due);
        if (!(rate > -1.0) || (rate == 0.0 && pmt == 0.0))
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        if (rate == 0.0)
        {
            return FiniteResult(-(pv + fv) / pmt, out result);
        }
        double payment = dueFlag != 0.0 ? pmt * (1.0 + rate) / rate : pmt / rate;
        double future = -fv + payment;
        double present = pv + payment;
        if (future < 0.0 && present < 0.0)
        {
            future = -future;
            present = -present;
        }
        else if (future <= 0.0 || present <= 0.0)
        {
            result = 0.0;
            return FinancialStatus.InvalidProcedureCall;
        }
        // Separate MathKernel.Log calls preserve ACE/Excel rounding.
        return FiniteResult((MathKernel.Log(future) - MathKernel.Log(present)) / MathKernel.Log(1.0 + rate), out result);
    }

    private static FinancialStatus TryRateEval(double r, double nper, double pmt, double pv, double fv, double dueFlag, out double value)
    {
        if (!double.IsFinite(r))
        {
            value = 0.0;
            return FinancialStatus.Overflow;
        }
        double v;
        if (r == 0.0)
        {
            v = pv + pmt * nper + fv;
        }
        else
        {
            double baseVal = r + 1.0;
            double growth = Math.Pow(baseVal, nper);
            if (double.IsNaN(growth))
            {
                value = 0.0;
                return FinancialStatus.InvalidProcedureCall;
            }
            if (double.IsInfinity(growth))
            {
                value = 0.0;
                return FinancialStatus.Overflow;
            }
            double t2 = dueFlag != 0.0 ? baseVal : 1.0;
            double annuity = pmt * t2 * (growth - 1.0) / r;
            v = pv * growth + annuity + fv;
        }
        if (!double.IsFinite(v))
        {
            value = 0.0;
            return FinancialStatus.Overflow;
        }
        value = v;
        return FinancialStatus.Ok;
    }

    public static FinancialStatus TryRate(double nper, double pmt, double pv, double fv, double due, double guess, out double result)
    {
        const double Tolerance = 1e-7;
        const double Nudge = 1e-5;
        const int MaxSteps = 40;

        result = 0.0;
        if (!(nper > 0.0))
        {
            return FinancialStatus.InvalidProcedureCall;
        }
        double dueFlag = DueFlag(due);
        double r0 = guess;
        FinancialStatus status = TryRateEval(r0, nper, pmt, pv, fv, dueFlag, out double y0);
        if (status != FinancialStatus.Ok)
        {
            return status;
        }
        double r1 = y0 > 0.0 ? r0 / 2.0 : r0 * 2.0;
        status = TryRateEval(r1, nper, pmt, pv, fv, dueFlag, out double y1);
        if (status != FinancialStatus.Ok)
        {
            return status;
        }
        for (int step = 0; step < MaxSteps; step++)
        {
            if (y1 == y0)
            {
                r0 = r1 > r0 ? r0 - Nudge : r0 + Nudge;
                status = TryRateEval(r0, nper, pmt, pv, fv, dueFlag, out y0);
                if (status != FinancialStatus.Ok)
                {
                    return status;
                }
                if (y1 == y0)
                {
                    return FinancialStatus.InvalidProcedureCall;
                }
            }
            r0 = r1 - (r1 - r0) * y1 / (y1 - y0);
            if (!double.IsFinite(r0))
            {
                return FinancialStatus.Overflow;
            }
            status = TryRateEval(r0, nper, pmt, pv, fv, dueFlag, out y0);
            if (status != FinancialStatus.Ok)
            {
                return status;
            }
            if (Math.Abs(y0) < Tolerance)
            {
                result = r0;
                return FinancialStatus.Ok;
            }
            (r0, r1) = (r1, r0);
            (y0, y1) = (y1, y0);
        }
        return FinancialStatus.InvalidProcedureCall;
    }
}
