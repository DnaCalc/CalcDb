using CalcDb.Foundation;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Tests;

/// <summary>
/// Deterministic tests for <see cref="PortableClock"/> and two-token month+day locale date parsing in
/// <c>StandIns.Locale.cs</c> (<c>RQ-PORT-01</c>, <c>H-05</c>).
/// </summary>
public sealed class PortableClockAndLocaleDateTests
{
    [Fact]
    public void PortableClock_push_overrides_and_restores_nested_scopes_deterministically()
    {
        var t1 = new DateTime(2031, 6, 15, 14, 22, 33, DateTimeKind.Unspecified);
        var t2 = new DateTime(2027, 11, 2, 8, 5, 9, DateTimeKind.Unspecified);
        var utc1 = new DateTimeOffset(2031, 6, 15, 12, 22, 33, TimeSpan.Zero);

        using (PortableClock.Push(new FixedPortableClock(t1, utc1)))
        {
            Assert.Equal(t1, PortableClock.LocalNow);
            Assert.Equal(new DateTime(2031, 6, 15), PortableClock.Today);
            Assert.Equal(utc1, PortableClock.UtcNow);

            using (PortableClock.Push(() => t2))
            {
                Assert.Equal(t2, PortableClock.LocalNow);
                Assert.Equal(new DateTime(2027, 11, 2), PortableClock.Today);
            }

            Assert.Equal(t1, PortableClock.LocalNow);
            Assert.Equal(utc1, PortableClock.UtcNow);
        }
    }

    [Theory]
    [InlineData(2031, 1033u, "Mar 5", 2031, 3, 5)]
    [InlineData(2027, 1033u, "Mar 5", 2027, 3, 5)]
    [InlineData(2031, 1033u, "5/3", 2031, 5, 3)]
    [InlineData(2029, 2057u, "5/3", 2029, 3, 5)]
    [InlineData(2024, 1033u, "Feb 29", 2024, 2, 29)]
    public void StandIns_two_token_month_day_date_parsing_uses_injected_PortableClock_year(
        int injectedYear,
        uint lcid,
        string input,
        int expectedYear,
        int expectedMonth,
        int expectedDay)
    {
        Assert.True(StandIns.TryGetLocaleProfile(lcid, out StandIns.LocaleProfile profile));

        using (PortableClock.Push(new FixedPortableClock(new DateTime(injectedYear, 6, 15, 10, 0, 0))))
        {
            int hr = StandIns.ParseDateString(input, in profile, flags: 0, out double oaDate);
            Assert.Equal(0, hr);
            DateTime parsed = DateTime.FromOADate(oaDate);
            Assert.Equal(new DateTime(expectedYear, expectedMonth, expectedDay), parsed);
        }
    }
}
