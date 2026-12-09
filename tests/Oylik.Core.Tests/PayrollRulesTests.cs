using Oylik.Core.Domain;

namespace Oylik.Core.Tests;

public class PayrollRulesTests
{
    private readonly AppSettings _settings = new();
    private readonly TestClock _clock = TestClock.Default();
    private PayrollEngine NewEngine() => new(_settings, _clock);

    private static PayrollPeriod Period(int year, int month, PeriodStatus status = PeriodStatus.Open) =>
        new() { Year = year, Month = month, Status = status };

    private (PayrollEngine engine, Employee employee, PayrollPeriod period, PayrollLine line) Setup(long salary = 6_000_000)
    {
        var engine = NewEngine();
        var employee = engine.CreateEmployee("Олим ака (тест)", salary);
        var period = engine.CreatePeriod(new MonthKey(2026, 10), [employee], []);
        return (engine, employee, period, period.Lines.Single());
    }

    // ----- R1 -----

    [Fact]
    public void R1_DailyRate_is_salary_divided_by_30_rounded()
    {
        PayrollMath.DailyRate(6_000_000, 30).Should().Be(200_000);
        PayrollMath.DailyRate(7_000_000, 30).Should().Be(233_333);
        PayrollMath.DailyRate(5_000_000, 30).Should().Be(166_667);
        PayrollMath.DailyRate(45, 30).Should().Be(2); // 1.5 → 2 (AwayFromZero)
    }

    [Fact]
    public void R1_salary_change_recalculates_auto_daily_rate()
    {
        var employee = new Employee();
        employee.SetMonthlySalary(6_000_000, 30);
        employee.DailyRate.Should().Be(200_000);
        employee.SetMonthlySalary(7_500_000, 30);
        employee.DailyRate.Should().Be(250_000);
    }

    [Fact]
    public void R1_manual_daily_rate_is_kept_when_salary_changes()
    {
        var employee = new Employee();
        employee.SetMonthlySalary(6_000_000, 30);
        employee.SetDailyRateManual(180_000);
        employee.DailyRateIsManual.Should().BeTrue();

        employee.SetMonthlySalary(9_000_000, 30);
        employee.DailyRate.Should().Be(180_000);
    }

    // ----- R2–R4 -----

    [Fact]
    public void R2_R3_R4_total_advances_and_remainder()
    {
        var (engine, _, period, line) = Setup();
        engine.SetDaysWorked(period, line, 26);
        engine.AddAdvance(period, line, new DateOnly(2026, 10, 5), 500_000, null);
        engine.AddAdvance(period, line, new DateOnly(2026, 10, 15), 1_000_000, null);

        line.Total.Should().Be(5_200_000);
        line.AdvanceTotal.Should().Be(1_500_000);
        line.Remainder.Should().Be(3_700_000);
    }

    [Fact]
    public void R2_half_days_are_rounded_to_sum()
    {
        PayrollMath.Total(20.5m, 166_667).Should().Be(3_416_674); // 3 416 673,5 → 3 416 674
    }

    [Fact]
    public void R4_remainder_can_be_negative()
    {
        var (engine, _, period, line) = Setup();
        engine.SetDaysWorked(period, line, 5);
        engine.AddAdvance(period, line, new DateOnly(2026, 10, 1), 2_200_000, null);
        line.Remainder.Should().Be(-1_200_000);
    }

    [Fact]
    public void R3_carry_over_debt_is_part_of_advance_total()
    {
        var line = new PayrollLine { DailyRate = 200_000, DaysWorked = 26 };
        line.Advances.Add(new Advance { Amount = 1_200_000, Kind = AdvanceKind.CarryOverDebt });
        line.Advances.Add(new Advance { Amount = 500_000, Kind = AdvanceKind.Cash });
        line.AdvanceTotal.Should().Be(1_700_000);
    }

    // ----- R5 -----

    [Fact]
    public void R5_new_period_copies_active_employees_only()
    {
        var engine = NewEngine();
        var a = engine.CreateEmployee("Бахтиёр", 6_000_000);
        var b = engine.CreateEmployee("Сардор", 7_000_000);
        b.IsActive = false;

        var period = engine.CreatePeriod(new MonthKey(2026, 10), [a, b], []);

        period.Lines.Should().ContainSingle();
        var line = period.Lines[0];
        line.EmployeeId.Should().Be(a.Id);
        line.MonthlySalary.Should().Be(6_000_000);
        line.DailyRate.Should().Be(200_000);
        line.DaysWorked.Should().Be(0);
        line.Advances.Should().BeEmpty();
    }

    [Fact]
    public void R5_next_key_follows_latest_period_or_current_month()
    {
        var engine = NewEngine();
        engine.NextPeriodKey([]).Should().Be(new MonthKey(2026, 10));
        engine.NextPeriodKey([Period(2026, 9), Period(2026, 12)]).Should().Be(new MonthKey(2027, 1));
    }

    [Fact]
    public void R5_duplicate_period_is_rejected()
    {
        var engine = NewEngine();
        var act = () => engine.CreatePeriod(new MonthKey(2026, 10), [], [Period(2026, 10)]);
        act.Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.PeriodExists);
    }

    [Fact]
    public void R5_new_period_is_rejected_while_a_period_is_open()
    {
        var engine = NewEngine();
        var sep = engine.CreatePeriod(new MonthKey(2026, 9), [], []);

        var act = () => engine.CreatePeriod(new MonthKey(2026, 10), [], [sep]);

        var ex = act.Should().Throw<DomainException>().Which;
        ex.Error.Should().Be(DomainError.OpenPeriodExists);
        ex.Args.Should().Equal(sep.Key);
    }

    [Fact]
    public void R5_new_period_is_created_when_all_periods_are_closed()
    {
        var engine = NewEngine();
        var employee = engine.CreateEmployee("Санжар", 5_000_000);
        var sep = engine.CreatePeriod(new MonthKey(2026, 9), [employee], []);
        engine.Close(sep, null, [employee]);

        var oct = engine.CreatePeriod(new MonthKey(2026, 10), [employee], [sep]);

        oct.IsClosed.Should().BeFalse();
        oct.FindLine(employee.Id).Should().NotBeNull();
    }

    // ----- R6 -----

    private (PayrollEngine engine, Employee employee, PayrollPeriod sep, PayrollLine line) SeptemberWithDebt()
    {
        var engine = NewEngine();
        var employee = engine.CreateEmployee("Олим ака (тест)", 6_000_000);
        var sep = engine.CreatePeriod(new MonthKey(2026, 9), [employee], []);
        var line = sep.Lines.Single();
        engine.SetDaysWorked(sep, line, 5); // 1 000 000
        engine.AddAdvance(sep, line, new DateOnly(2026, 9, 10), 2_200_000, null);
        line.Remainder.Should().Be(-1_200_000);
        return (engine, employee, sep, line);
    }

    [Fact]
    public void R6_close_creates_next_period_and_carry_over_debt()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();

        var result = engine.Close(sep, null, [employee]);

        sep.Status.Should().Be(PeriodStatus.Closed);
        sep.ClosedAt.Should().Be(_clock.GetUtcNow());
        result.NextPeriodCreated.Should().BeTrue();
        var oct = result.NextPeriod!;
        oct.Key.Should().Be(new MonthKey(2026, 10));
        var debt = oct.FindLine(employee.Id)!.Advances.Single();
        debt.Kind.Should().Be(AdvanceKind.CarryOverDebt);
        debt.Amount.Should().Be(1_200_000);
        debt.Date.Should().Be(new DateOnly(2026, 10, 1));
        debt.Note.Should().Be("Sentyabr qarzi");
        debt.SourcePeriodId.Should().Be(sep.Id);
    }

    [Fact]
    public void R6_close_adds_line_for_inactive_debtor_in_existing_next_period()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        employee.IsActive = false;
        // Oktabr allaqachon bor, sentyabr ochiq — masalan, sentyabr qayta ochilgan (R8); R5 guard'i bu holatni yaratmaydi
        var oct = engine.CreatePeriod(new MonthKey(2026, 10), [employee], []);
        oct.Lines.Should().BeEmpty();

        engine.Close(sep, oct, [employee]);

        oct.FindLine(employee.Id)!.AdvanceTotal.Should().Be(1_200_000);
    }

    [Fact]
    public void R6_close_without_debt_does_nothing_for_paid_lines()
    {
        var engine = NewEngine();
        var employee = engine.CreateEmployee("Бахтиёр", 6_000_000);
        var sep = engine.CreatePeriod(new MonthKey(2026, 9), [employee], []);
        engine.SetDaysWorked(sep, sep.Lines[0], 26);

        var result = engine.Close(sep, null, [employee]);

        result.NextPeriod.Should().BeNull();
        result.CarriedDebts.Should().BeEmpty();
    }

    [Fact]
    public void R6_R8_close_reopen_close_leaves_exactly_one_debt()
    {
        var (engine, employee, sep, line) = SeptemberWithDebt();
        var oct = engine.Close(sep, null, [employee]).NextPeriod!;
        var octLine = oct.FindLine(employee.Id)!;

        var removed = engine.Reopen(sep, [sep, oct]).RemovedAdvances;
        removed.Should().ContainSingle();
        octLine.Advances.Should().BeEmpty();
        sep.Status.Should().Be(PeriodStatus.Open);
        sep.ClosedAt.Should().BeNull();

        engine.AddAdvance(sep, line, new DateOnly(2026, 9, 20), 300_000, null);
        engine.Close(sep, oct, [employee]);

        octLine.Advances.Should().ContainSingle().Which.Amount.Should().Be(1_500_000);
    }

    [Fact]
    public void R6_close_is_idempotent_for_same_source()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        var oct = engine.Close(sep, null, [employee]).NextPeriod!;
        // Holatni sun'iy ravishda qayta ochamiz, lekin qarz yozuvini qoldiramiz.
        sep.Status = PeriodStatus.Open;

        engine.Close(sep, oct, [employee]);

        oct.FindLine(employee.Id)!.Advances.Should().ContainSingle().Which.Amount.Should().Be(1_200_000);
    }

    [Fact]
    public void R6_cannot_close_twice_or_into_closed_next()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        var oct = Period(2026, 10, PeriodStatus.Closed);

        engine.Invoking(e => e.Close(sep, oct, [employee]))
            .Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.NextPeriodClosed);

        engine.Close(sep, null, [employee]);
        engine.Invoking(e => e.Close(sep, null, [employee]))
            .Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.PeriodClosed);
    }

    // ----- R7 -----

    [Fact]
    public void R7_closed_period_is_read_only()
    {
        var (engine, employee, period, line) = Setup();
        engine.Close(period, null, [employee]);

        engine.Invoking(e => e.SetDaysWorked(period, line, 10)).Should().Throw<DomainException>();
        engine.Invoking(e => e.SetMonthlySalary(period, line, employee, 1)).Should().Throw<DomainException>();
        engine.Invoking(e => e.SetDailyRate(period, line, employee, 1)).Should().Throw<DomainException>();
        engine.Invoking(e => e.AddAdvance(period, line, new DateOnly(2026, 10, 1), 1, null)).Should().Throw<DomainException>();
        engine.Invoking(e => e.RemoveLine(period, line)).Should().Throw<DomainException>();
    }

    // ----- R8 -----

    /// <summary>Sentyabr (qarz) → Oktabr → Noyabr yopiq, Dekabr ochiq: har biri keyingisiga 1 200 000 qarz ko'chirgan.</summary>
    private (PayrollEngine engine, Employee employee, PayrollPeriod[] all) FourMonthChain()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        var oct = engine.Close(sep, null, [employee], [sep]).NextPeriod!;
        var nov = engine.Close(oct, null, [employee], [sep, oct]).NextPeriod!;
        var dec = engine.Close(nov, null, [employee], [sep, oct, nov]).NextPeriod!;
        dec.IsClosed.Should().BeFalse();
        foreach (var p in new[] { oct, nov, dec })
            p.FindLine(employee.Id)!.Advances.Should().ContainSingle(a => a.Kind == AdvanceKind.CarryOverDebt).Which.Amount.Should().Be(1_200_000);
        return (engine, employee, [sep, oct, nov, dec]);
    }

    private static IEnumerable<Advance> Debts(PayrollPeriod p) => p.Lines.SelectMany(l => l.Advances).Where(a => a.Kind == AdvanceKind.CarryOverDebt);

    [Fact]
    public void R8_reopening_an_old_month_reopens_every_later_closed_month_newest_first()
    {
        var (engine, _, all) = FourMonthChain();
        var (sep, oct, nov, dec) = (all[0], all[1], all[2], all[3]);
        engine.Audit.Clear();

        var result = engine.Reopen(sep, all);

        result.Reopened.Should().Equal(nov, oct, sep);
        all.Should().OnlyContain(p => !p.IsClosed && p.ClosedAt == null);
        result.RemovedAdvances.Should().HaveCount(3);
        result.RemovedAdvances.Select(a => a.SourcePeriodId).Should().BeEquivalentTo(new[] { sep.Id, oct.Id, nov.Id });
        Debts(oct).Should().BeEmpty("Sentyabr qarzi Oktabrdan olib tashlandi");
        Debts(nov).Should().BeEmpty();
        Debts(dec).Should().BeEmpty();
        engine.Audit.Where(a => a.NewValue == "Open").Select(a => a.EntityId).Should().Equal(nov.Id, oct.Id, sep.Id);

        engine.Reopen(sep, all).Reopened.Should().BeEmpty("ochiq oy — hech narsa");
    }

    [Fact]
    public void R8_chain_only_includes_later_closed_months()
    {
        var (engine, _, all) = FourMonthChain();
        var result = engine.Reopen(all[2], all); // Noyabr

        result.Reopened.Should().Equal(all[2]);
        all[0].IsClosed.Should().BeTrue();
        all[1].IsClosed.Should().BeTrue();
        Debts(all[1]).Should().ContainSingle("Sentyabr qarzi joyida");
        Debts(all[3]).Should().BeEmpty();
    }

    [Fact]
    public void R6_5_reclosing_in_order_after_a_chain_reopen_leaves_exactly_one_debt_each()
    {
        var (engine, employee, all) = FourMonthChain();
        var (sep, oct, nov, dec) = (all[0], all[1], all[2], all[3]);
        engine.Reopen(sep, all);

        var error = engine.Invoking(e => e.Close(oct, nov, [employee], all)).Should().Throw<DomainException>().Which;
        error.Error.Should().Be(DomainError.PreviousPeriodOpen);
        error.Args.Should().Equal(sep.Key);
        oct.IsClosed.Should().BeFalse();

        engine.Close(sep, oct, [employee], all);
        engine.Close(oct, nov, [employee], all);
        engine.Close(nov, dec, [employee], all);

        foreach (var p in new[] { oct, nov, dec })
            Debts(p).Should().ContainSingle().Which.Amount.Should().Be(1_200_000);
        dec.IsClosed.Should().BeFalse();
    }

    [Fact]
    public void R6_5_latest_month_closes_when_no_earlier_month_is_open()
    {
        var (engine, employee, all) = FourMonthChain();
        var dec = all[3];
        engine.Close(dec, null, [employee], all).NextPeriod.Should().NotBeNull("qarz — Yanvar yaratiladi");
        dec.IsClosed.Should().BeTrue();
    }

    [Fact]
    public void R8_reopen_writes_audit()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        var oct = engine.Close(sep, null, [employee]).NextPeriod!;
        engine.Audit.Clear();

        engine.Reopen(sep, [sep, oct]);

        engine.Audit.Should().Contain(a => a.EntityId == sep.Id && a.NewValue == "Open");
    }

    // ----- R9 -----

    [Fact]
    public void R9_salary_change_in_open_period_updates_line_and_card()
    {
        var (engine, employee, period, line) = Setup();

        engine.SetMonthlySalary(period, line, employee, 7_500_000);

        line.MonthlySalary.Should().Be(7_500_000);
        line.DailyRate.Should().Be(250_000);
        employee.MonthlySalary.Should().Be(7_500_000);
        employee.DailyRate.Should().Be(250_000);
    }

    [Fact]
    public void R9_daily_rate_change_marks_manual_and_updates_card()
    {
        var (engine, employee, period, line) = Setup();

        engine.SetDailyRate(period, line, employee, 180_000);
        engine.SetMonthlySalary(period, line, employee, 9_000_000);

        line.DailyRate.Should().Be(180_000);
        employee.DailyRate.Should().Be(180_000);
        employee.DailyRateIsManual.Should().BeTrue();
    }

    [Fact]
    public void R9_closed_periods_are_not_touched_by_card_changes()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        var oct = engine.Close(sep, null, [employee]).NextPeriod!;
        var sepLine = sep.FindLine(employee.Id)!;

        engine.SetMonthlySalary(oct, oct.FindLine(employee.Id)!, employee, 9_000_000);

        sepLine.MonthlySalary.Should().Be(6_000_000);
        sepLine.DailyRate.Should().Be(200_000);
    }

    // ----- R9 (0.3.5): joriy oydan boshlab -----

    /// <summary>Sentyabr→dekabr ketma-ket yopiladi (dekabr ochiq); <paramref name="now"/> — soat (joriy oy).</summary>
    private (PayrollEngine engine, Employee employee, List<PayrollPeriod> periods) Chain(DateTimeOffset now, int lastMonth = 12)
    {
        var engine = NewEngine();
        var employee = engine.CreateEmployee("Sinov Xodim", 6_000_000);
        var periods = new List<PayrollPeriod> { engine.CreatePeriod(new MonthKey(2026, 9), [employee], []) };
        while (periods[^1].Key < new MonthKey(lastMonth > 12 ? 2027 : 2026, lastMonth > 12 ? lastMonth - 12 : lastMonth))
        {
            var last = periods[^1];
            engine.Close(last, null, [employee], periods).NextPeriod.Should().BeNull("qarz yo'q — keyingi oy alohida ochiladi");
            periods.Add(engine.CreatePeriod(last.Key.Next(), [employee], periods));
        }
        _clock.Now = now;
        return (engine, employee, periods);
    }

    private static PayrollLine LineOf(List<PayrollPeriod> periods, int year, int month, Employee e) =>
        periods.Single(p => p.Key == new MonthKey(year, month)).FindLine(e.Id)!;

    private static readonly DateTimeOffset December10 = new(2026, 12, 10, 10, 0, 0, TimeSpan.FromHours(5));

    [Fact]
    public void R9_card_salary_reaches_the_current_month_but_not_a_reopened_earlier_one()
    {
        var (engine, employee, periods) = Chain(December10);
        engine.Reopen(periods[0], periods).Reopened.Should().HaveCount(3, "sentyabr, oktabr, noyabr qayta ochildi");
        periods.Should().OnlyContain(p => !p.IsClosed);

        engine.SetEmployeeSalary(employee, 9_000_000, periods);

        (employee.MonthlySalary, employee.DailyRate).Should().Be((9_000_000L, 300_000L));
        LineOf(periods, 2026, 12, employee).Should().Match<PayrollLine>(l => l.MonthlySalary == 9_000_000 && l.DailyRate == 300_000);
        foreach (var m in new[] { 9, 10, 11 })
            LineOf(periods, 2026, m, employee).Should().Match<PayrollLine>(l => l.MonthlySalary == 6_000_000 && l.DailyRate == 200_000,
                "joriy oydan oldingi oy — ochiq bo'lsa ham o'zgarmaydi");
        engine.Audit.Should().ContainSingle(a => a.Entity == "Employee" && a.Field == "MonthlySalary")
            .Which.Comment.Should().Be("R9: karta va Dekabr 2026");

        engine.SetEmployeeDailyRate(employee, 250_000, periods);
        LineOf(periods, 2026, 12, employee).DailyRate.Should().Be(250_000);
        LineOf(periods, 2026, 11, employee).DailyRate.Should().Be(200_000);
        engine.ResetEmployeeDailyRate(employee, periods);
        (employee.DailyRateIsManual, LineOf(periods, 2026, 12, employee).DailyRate, LineOf(periods, 2026, 11, employee).DailyRate)
            .Should().Be((false, 300_000L, 200_000L));
    }

    [Fact]
    public void R9_past_month_row_edit_changes_only_that_row()
    {
        var (engine, employee, periods) = Chain(December10);
        engine.Reopen(periods[0], periods);
        var sep = periods[0];
        var sepLine = sep.FindLine(employee.Id)!;

        engine.SetMonthlySalary(sep, sepLine, employee, 7_500_000, periods);

        (sepLine.MonthlySalary, sepLine.DailyRate).Should().Be((7_500_000L, 250_000L), "avtomatik kunlik ÷30 — shu qatorda");
        (employee.MonthlySalary, employee.DailyRate, employee.DailyRateIsManual).Should().Be((6_000_000L, 200_000L, false), "karta o'zgarmaydi");
        LineOf(periods, 2026, 12, employee).MonthlySalary.Should().Be(6_000_000, "dekabr o'zgarmaydi");
        engine.Audit.Should().NotContain(a => a.Entity == "Employee" && a.Field != "Created");
        engine.Audit.Should().Contain(a => a.EntityId == sepLine.Id && a.Field == "MonthlySalary"
                                           && a.Comment == "R9: faqat Sentyabr 2026 qatori (o'tgan oy, karta o'zgarmaydi)");

        engine.SetDailyRate(sep, sepLine, employee, 180_000, periods);
        sepLine.DailyRate.Should().Be(180_000);
        employee.DailyRateIsManual.Should().BeFalse("o'tgan oy kunligi kartaga o'tmaydi");
        engine.SetMonthlySalary(sep, sepLine, employee, 9_000_000, periods);
        sepLine.DailyRate.Should().Be(180_000, "qatorda qo'lda kunlik (oklad ÷30 emas) — saqlanadi");
        engine.ResetDailyRate(sep, sepLine, employee, periods);
        sepLine.DailyRate.Should().Be(300_000, "qator okladi ÷30");
        LineOf(periods, 2026, 12, employee).DailyRate.Should().Be(200_000);
    }

    [Fact]
    public void R9_current_month_row_edit_updates_the_card_and_later_open_months()
    {
        var (engine, employee, periods) = Chain(December10, lastMonth: 13);
        engine.Reopen(periods.Single(p => p.Key == new MonthKey(2026, 12)), periods);
        var dec = periods.Single(p => p.Key == new MonthKey(2026, 12));

        engine.SetMonthlySalary(dec, dec.FindLine(employee.Id)!, employee, 9_000_000, periods);

        employee.MonthlySalary.Should().Be(9_000_000);
        LineOf(periods, 2027, 1, employee).Should().Match<PayrollLine>(l => l.MonthlySalary == 9_000_000 && l.DailyRate == 300_000, "keyingi ochiq oy");
        LineOf(periods, 2026, 11, employee).MonthlySalary.Should().Be(6_000_000, "yopiq");
        engine.Audit.Should().ContainSingle(a => a.Entity == "Employee" && a.Field == "MonthlySalary")
            .Which.Comment.Should().Be("R9: karta va Dekabr 2026, Yanvar 2027");

        engine.SetDailyRate(dec, dec.FindLine(employee.Id)!, employee, 250_000, periods);
        (employee.DailyRate, employee.DailyRateIsManual, LineOf(periods, 2027, 1, employee).DailyRate).Should().Be((250_000L, true, 250_000L));
        var jan = periods.Single(p => p.Key == new MonthKey(2027, 1));
        engine.SetMonthlySalary(jan, jan.FindLine(employee.Id)!, employee, 10_000_000, periods);
        (employee.MonthlySalary, LineOf(periods, 2026, 12, employee).MonthlySalary).Should().Be((10_000_000L, 9_000_000L), "keyingi oy qatori — karta, oldingisi emas");
    }

    [Fact]
    public void R9_card_only_when_the_current_month_has_no_period_yet()
    {
        var (engine, employee, periods) = Chain(new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.FromHours(5)));

        engine.SetEmployeeSalary(employee, 9_000_000, periods);

        employee.MonthlySalary.Should().Be(9_000_000);
        LineOf(periods, 2026, 12, employee).MonthlySalary.Should().Be(6_000_000, "dekabr — o'tgan oy (joriy — yanvar, davri yo'q)");
        engine.Audit.Should().ContainSingle(a => a.Entity == "Employee" && a.Field == "MonthlySalary")
            .Which.Comment.Should().Be("R9: faqat karta (Yanvar 2027 va keyingi ochiq oylarda qator yo'q)");
        engine.Close(periods[^1], null, [employee], periods);
        engine.CreatePeriod(new MonthKey(2027, 1), [employee], periods).FindLine(employee.Id)!.MonthlySalary.Should().Be(9_000_000, "yanvar kartadan");
    }

    [Fact]
    public void R9_card_change_keeps_the_carried_debt()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        var oct = engine.Close(sep, null, [employee]).NextPeriod!;
        var octLine = oct.FindLine(employee.Id)!;
        var debt = octLine.Advances.Single(a => a.Kind == AdvanceKind.CarryOverDebt);
        engine.SetDaysWorked(oct, octLine, 10);

        engine.SetEmployeeSalary(employee, 9_000_000, [sep, oct]);

        octLine.Total.Should().Be(3_000_000);
        octLine.Advances.Should().ContainSingle().Which.Should().BeSameAs(debt);
        octLine.Remainder.Should().Be(3_000_000 - debt.Amount);
        sep.FindLine(employee.Id)!.MonthlySalary.Should().Be(6_000_000);
    }

    [Theory]
    [InlineData("2026-11-30T19:00:00Z", 12)] // 1-dekabr 00:00 Toshkent
    [InlineData("2026-11-30T18:59:59Z", 11)]
    public void R9_current_month_is_the_local_calendar_month(string utc, int month)
    {
        _clock.Now = DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture);
        NewEngine().CurrentMonth.Should().Be(new MonthKey(2026, month));
    }

    // ----- R10 -----

    [Fact]
    public void R10_line_can_be_removed_only_when_empty()
    {
        var (engine, _, period, line) = Setup();
        engine.SetDaysWorked(period, line, 1);
        engine.Invoking(e => e.RemoveLine(period, line))
            .Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.LineNotEmpty);

        engine.SetDaysWorked(period, line, 0);
        var advance = engine.AddAdvance(period, line, new DateOnly(2026, 10, 1), 100_000, null);
        engine.Invoking(e => e.RemoveLine(period, line)).Should().Throw<DomainException>();

        engine.RemoveAdvance(period, line, advance);
        engine.RemoveLine(period, line);
        period.Lines.Should().BeEmpty();
    }

    /// <summary>B4 (2c): jadvalli qatorda kun 0 — lekin ishlangan daqiqa yoki hisoblangan summa bo'lsa ham olib tashlanmaydi.</summary>
    [Fact]
    public void R10_schedule_line_with_worked_minutes_or_pay_cannot_be_removed()
    {
        var (engine, _, period, line) = Setup();
        line.PayMode = PayMode.Schedule;
        line.WorkedMinutes = 480;
        line.BasePay = 272_727;
        PayrollEngine.CanRemoveLine(line).Should().BeFalse();
        engine.Invoking(e => e.RemoveLine(period, line))
            .Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.LineNotEmpty);

        line.BasePay = 0;
        PayrollEngine.CanRemoveLine(line).Should().BeFalse("ishlangan daqiqa — davomat bor");
        (line.WorkedMinutes, line.OvertimePay) = (0, 10_000);
        PayrollEngine.CanRemoveLine(line).Should().BeFalse("ortiqcha ish summasi");
        line.OvertimePay = 0;
        PayrollEngine.CanRemoveLine(line).Should().BeTrue();
        engine.RemoveLine(period, line);
        period.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Carry_over_debt_cannot_be_removed_by_hand()
    {
        var (engine, employee, sep, _) = SeptemberWithDebt();
        var oct = engine.Close(sep, null, [employee]).NextPeriod!;
        var line = oct.FindLine(employee.Id)!;

        engine.Invoking(e => e.RemoveAdvance(oct, line, line.Advances[0]))
            .Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.CarryOverReadOnly);
    }

    /// <summary>H2: avans summasi almashtiriladi (audit eski→yangi); qarz yozuvi, 0 va yopiq oy — rad.</summary>
    [Fact]
    public void Advance_amount_is_replaced_with_audit_and_guarded()
    {
        var (engine, employee, sep, line) = SeptemberWithDebt();
        var advance = line.Advances.Single();
        engine.Audit.Clear();

        engine.SetAdvanceAmount(sep, advance, 800_000, "Excel'dan");
        (advance.Amount, line.Remainder).Should().Be((800_000L, 200_000L));
        engine.Audit.Should().ContainSingle().Which.Should().Match<AuditEntry>(a => a.Entity == "Advance" && a.EntityId == advance.Id && a.Field == "Amount"
            && a.OldValue == NumberText.Money(2_200_000) && a.NewValue == NumberText.Money(800_000) && a.Comment!.Contains("Excel'dan"));
        engine.SetAdvanceAmount(sep, advance, 800_000);
        engine.Audit.Should().ContainSingle("o'zgarmagan summa yozilmaydi");
        engine.Invoking(e => e.SetAdvanceAmount(sep, advance, 0)).Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.InvalidAmount);

        engine.AddAdvance(sep, line, new DateOnly(2026, 9, 11), 1_000_000, null);
        var oct = engine.Close(sep, null, [employee]).NextPeriod!;
        engine.Invoking(e => e.SetAdvanceAmount(sep, advance, 900_000)).Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.PeriodClosed);
        engine.Invoking(e => e.SetAdvanceAmount(oct, oct.FindLine(employee.Id)!.Advances[0], 1))
            .Should().Throw<DomainException>().Which.Error.Should().Be(DomainError.CarryOverReadOnly);
        advance.Amount.Should().Be(800_000);
    }

    // ----- R11 -----

    [Theory]
    [InlineData("6", AmountField.MonthlySalary, 6_000_000)]
    [InlineData("6,5", AmountField.MonthlySalary, 6_500_000)]
    [InlineData("6.5", AmountField.MonthlySalary, 6_500_000)]
    [InlineData("6 000 000", AmountField.MonthlySalary, 6_000_000)]
    [InlineData("999", AmountField.MonthlySalary, 999_000_000)]
    [InlineData("1000", AmountField.MonthlySalary, 1_000)]
    [InlineData("200", AmountField.DailyRate, 200_000)]
    [InlineData("1500", AmountField.Advance, 1_500_000)]
    [InlineData("9999", AmountField.Advance, 9_999_000)]
    [InlineData("10000", AmountField.Advance, 10_000)]
    [InlineData("200 000", AmountField.DailyRate, 200_000)]
    [InlineData("0", AmountField.DailyRate, 0)]
    public void R11_short_input_expands(string text, AmountField field, long expected)
    {
        ShortInput.TryParse(text, field, enabled: true, out var value).Should().BeTrue();
        value.Should().Be(expected);
    }

    [Fact]
    public void R11_short_input_can_be_disabled()
    {
        ShortInput.TryParse("6", AmountField.MonthlySalary, enabled: false, out var salary).Should().BeTrue();
        salary.Should().Be(6);
        ShortInput.TryParse("200", AmountField.Advance, enabled: false, out var advance).Should().BeTrue();
        advance.Should().Be(200);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-5")]
    public void R11_invalid_input_is_rejected(string text)
    {
        ShortInput.TryParse(text, AmountField.Advance, true, out _).Should().BeFalse();
    }

    // ----- Formatlash va kunlar -----

    [Fact]
    public void Money_and_days_are_formatted_like_spec()
    {
        NumberText.Money(6_000_000).Should().Be("6 000 000");
        NumberText.Money(-1_200_000).Should().Be("−1 200 000");
        NumberText.Money(0).Should().Be("0");
        NumberText.Days(26m).Should().Be("26");
        NumberText.Days(26.5m).Should().Be("26,5");
    }

    [Theory]
    [InlineData("26", true)]
    [InlineData("26,5", true)]
    [InlineData("31", true)]
    [InlineData("31,5", false)]
    [InlineData("26,3", false)]
    [InlineData("-1", false)]
    public void Days_are_0_to_31_with_half_steps(string text, bool valid)
    {
        NumberText.TryParseDays(text, out _).Should().Be(valid);
    }

    [Fact]
    public void Names_sort_with_russian_culture_ignoring_case()
    {
        string[] names = ["Шахноза", "алишер", "Анвар ака", "Бахтиёр", "Ёқубжон", "Akmal"];
        var sorted = names.Order(NameComparer.Instance).ToArray();
        // ru-RU: kirill avval, lotin keyin.
        sorted.Should().Equal("алишер", "Анвар ака", "Бахтиёр", "Ёқубжон", "Шахноза", "Akmal");
    }

    /// <summary>B4: ICU'siz (globalization-invariant) muhitda ru-RU yo'q — yiqilmaydi, harf farqsiz invariant taqqoslashga tushadi.</summary>
    [Fact]
    public void Name_comparer_falls_back_when_the_culture_is_missing()
    {
        var comparer = NameComparer.Create(() => throw new System.Globalization.CultureNotFoundException("ru-RU"));
        comparer.Compare("алишер", "АЛИШЕР").Should().Be(0);
        comparer.Equals("Sardor", "SARDOR").Should().BeTrue();
        string[] names = ["Шахноза", "алишер", "Бахтиёр", "Анвар ака"];
        names.Order(comparer).Should().Equal("алишер", "Анвар ака", "Бахтиёр", "Шахноза");
    }

    [Fact]
    public void Summary_sums_all_lines()
    {
        var (engine, _, period, line) = Setup();
        engine.SetDaysWorked(period, line, 26);
        engine.AddAdvance(period, line, new DateOnly(2026, 10, 1), 1_000_000, null);

        var s = PeriodSummary.Of(period.Lines);

        s.Should().Be(new PeriodSummary(1, 26, 5_200_000, 1_000_000, 4_200_000));
    }
}
