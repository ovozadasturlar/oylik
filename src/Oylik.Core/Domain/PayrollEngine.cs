namespace Oylik.Core.Domain;

public sealed record CloseResult(PayrollPeriod? NextPeriod, bool NextPeriodCreated, IReadOnlyList<Advance> CarriedDebts);

/// <summary>R8: qayta ochilgan oylar (eng yangisidan) va keyingi oylardan olib tashlangan «qarz» yozuvlari.</summary>
public sealed record ReopenResult(IReadOnlyList<PayrollPeriod> Reopened, IReadOnlyList<Advance> RemovedAdvances);

/// <summary>
/// 4.1 hisob qoidalari (R1–R10). Saqlashni bilmaydi: entity'larni o'zgartiradi va audit yozuvlarini
/// <see cref="Audit"/> ga yig'adi — chaqiruvchi ularni saqlaydi.
/// </summary>
public sealed partial class PayrollEngine(AppSettings settings, TimeProvider clock)
{
    public const string CarryOverNoteSuffix = "qarzi";

    public List<AuditEntry> Audit { get; } = [];

    private DateTimeOffset Now => clock.GetUtcNow();

    // ---------- Oy yaratish (R5) ----------

    /// <summary>R5: eng oxirgi oydan keyingi oy; oy yo'q bo'lsa — joriy oy.</summary>
    public MonthKey NextPeriodKey(IEnumerable<PayrollPeriod> existing)
    {
        var keys = existing.Select(p => p.Key).ToList();
        if (keys.Count == 0)
        {
            var local = clock.GetLocalNow();
            return new MonthKey(local.Year, local.Month);
        }
        return keys.Max().Next();
    }

    /// <summary>R5: yangi oy faqat barcha mavjud oylar yopiq bo'lsa ochiladi.</summary>
    public PayrollPeriod CreatePeriod(MonthKey key, IEnumerable<Employee> employees, IEnumerable<PayrollPeriod> existing)
    {
        var periods = existing as IReadOnlyCollection<PayrollPeriod> ?? existing.ToList();
        if (periods.Any(p => p.Key == key))
            throw new DomainException(DomainError.PeriodExists, $"{key.DisplayName} allaqachon mavjud.", key);
        if (periods.Where(p => !p.IsClosed).OrderBy(p => p.Key).FirstOrDefault() is { } open)
            throw new DomainException(DomainError.OpenPeriodExists, $"Avval ochiq oyni yoping — {open.Key.DisplayName}.", open.Key);
        return NewPeriod(key, employees);
    }

    /// <summary>Oy yaratish (guard'siz): R6.2 — yopilayotgan oy qarzdorlari uchun keyingi oy.</summary>
    private PayrollPeriod NewPeriod(MonthKey key, IEnumerable<Employee> employees)
    {
        var period = new PayrollPeriod { Year = key.Year, Month = key.Month };
        foreach (var employee in employees.Where(e => e.IsActive))
            period.Lines.Add(NewLine(period, employee));

        Log("PayrollPeriod", period.Id, "Status", null, "Open", $"{key.DisplayName} ochildi");
        return period;
    }

    private static PayrollLine NewLine(PayrollPeriod period, Employee employee) => new()
    {
        PeriodId = period.Id,
        EmployeeId = employee.Id,
        Employee = employee,
        MonthlySalary = employee.MonthlySalary,
        DailyRate = employee.DailyRate,
        DaysWorked = 0,
        BranchId = employee.BranchId,
        PayMode = employee.PayMode,
    };

    // ---------- Oyni yopish (R6) ----------

    /// <param name="period">Yopilayotgan oy.</param>
    /// <param name="next">Keyingi oy, agar mavjud bo'lsa.</param>
    /// <param name="employees">Barcha xodimlar (nofaollar ham) — keyingi oyda qator yaratish uchun.</param>
    /// <param name="periods">Barcha mavjud oylar — R6.5 tartib tekshiruvi (oldingi oy ochiq bo'lsa rad).</param>
    public CloseResult Close(PayrollPeriod period, PayrollPeriod? next, IEnumerable<Employee> employees, IEnumerable<PayrollPeriod>? periods = null)
    {
        period.EnsureOpen();
        if (periods is not null)
            EnsureNoPreviousOpen(period, periods);
        if (next is not null && next.Key != period.Key.Next())
            throw new ArgumentException("Keyingi oy noto'g'ri berilgan.", nameof(next));
        if (next is { IsClosed: true })
            throw new DomainException(DomainError.NextPeriodClosed, $"{next.Key.DisplayName} yopilgan — avval uni qayta oching.", next.Key);

        var employeeList = employees as IReadOnlyCollection<Employee> ?? employees.ToList();
        var employeesById = employeeList.ToDictionary(e => e.Id);

        period.Status = PeriodStatus.Closed;
        period.ClosedAt = Now;
        Log("PayrollPeriod", period.Id, "Status", "Open", "Closed", $"{period.Key.DisplayName} yopildi");

        var debtors = period.Lines.Where(l => l.Remainder < 0).ToList();
        bool created = false;
        var carried = new List<Advance>();

        if (debtors.Count > 0 && next is null)
        {
            next = NewPeriod(period.Key.Next(), employeeList); // R6.2: guard'siz (yopilayotgan oydan keyingi)
            created = true;
        }

        if (next is not null)
        {
            foreach (var line in period.Lines)
            {
                var nextLine = next.FindLine(line.EmployeeId);
                var existing = nextLine?.Advances.FirstOrDefault(a =>
                    a.Kind == AdvanceKind.CarryOverDebt && a.SourcePeriodId == period.Id);

                if (line.Remainder >= 0)
                {
                    // R6.4: to'langan — hech narsa. Eskidan qolgan yozuv bo'lsa olib tashlanadi.
                    if (existing is not null)
                        nextLine!.Advances.Remove(existing);
                    continue;
                }

                if (nextLine is null)
                {
                    var employee = line.Employee ?? employeesById.GetValueOrDefault(line.EmployeeId)
                        ?? throw new InvalidOperationException($"Xodim topilmadi: {line.EmployeeId}");
                    nextLine = NewLine(next, employee);
                    next.Lines.Add(nextLine);
                }

                var debt = -line.Remainder;
                if (existing is not null)
                {
                    // R6.3: idempotent — summa yangilanadi.
                    existing.Amount = debt;
                    carried.Add(existing);
                    continue;
                }

                var advance = new Advance
                {
                    PayrollLineId = nextLine.Id,
                    Kind = AdvanceKind.CarryOverDebt,
                    Amount = debt,
                    Date = next.Key.FirstDay,
                    Note = $"{period.Key.Name} {CarryOverNoteSuffix}",
                    SourcePeriodId = period.Id,
                    CreatedAt = Now,
                };
                nextLine.Advances.Add(advance);
                carried.Add(advance);
                Log("Advance", advance.Id, "Amount", null, NumberText.Money(debt), advance.Note);
            }
        }

        return new CloseResult(next, created, carried);
    }

    // ---------- Qayta ochish (R8) ----------

    /// <summary>R6.5: shu oydan oldingi eng eski ochiq oy bo'lsa — rad («Avval oldingi oyni yoping»).</summary>
    public static void EnsureNoPreviousOpen(PayrollPeriod period, IEnumerable<PayrollPeriod> periods)
    {
        if (periods.Where(p => !p.IsClosed && p.Key < period.Key).OrderBy(p => p.Key).FirstOrDefault() is { } open)
            throw new DomainException(DomainError.PreviousPeriodOpen, $"Avval oldingi oyni yoping — {open.Key.DisplayName}", open.Key);
    }

    /// <summary>R8 zanjiri: shu yopiq oy va undan keyingi barcha yopiq oylar (tartibda). Oy ochiq bo'lsa — bo'sh.</summary>
    public static IReadOnlyList<PayrollPeriod> ReopenChain(PayrollPeriod period, IEnumerable<PayrollPeriod> periods) =>
        !period.IsClosed
            ? []
            : periods.Where(p => p.IsClosed && p.Key >= period.Key).OrderBy(p => p.Key).ToList();

    /// <summary>
    /// R8: shu oy va undan keyingi barcha yopiq oylar qayta ochiladi — eng yangisidan boshlab. Har biri manba bo'lgan
    /// CarryOverDebt yozuvlari keyingi oydan olib tashlanadi; audit har oy uchun.
    /// </summary>
    public ReopenResult Reopen(PayrollPeriod period, IEnumerable<PayrollPeriod> periods)
    {
        var all = periods as IReadOnlyCollection<PayrollPeriod> ?? periods.ToList();
        var chain = ReopenChain(period, all);
        var removed = new List<Advance>();
        var reopened = new List<PayrollPeriod>();
        foreach (var p in chain.Reverse())
        {
            var next = all.FirstOrDefault(x => x.Key == p.Key.Next());
            if (next is not null)
            {
                foreach (var line in next.Lines)
                {
                    var own = line.Advances
                        .Where(a => a.Kind == AdvanceKind.CarryOverDebt && a.SourcePeriodId == p.Id)
                        .ToList();
                    foreach (var advance in own)
                    {
                        line.Advances.Remove(advance);
                        removed.Add(advance);
                    }
                }
            }

            p.Status = PeriodStatus.Open;
            p.ClosedAt = null;
            Log("PayrollPeriod", p.Id, "Status", "Closed", "Open", $"{p.Key.DisplayName} qayta ochildi");
            reopened.Add(p);
        }
        return new ReopenResult(reopened, removed);
    }

    // ---------- Qatorni tahrirlash (R1, R7, R9) ----------

    public void SetDaysWorked(PayrollPeriod period, PayrollLine line, decimal days, string? comment = null)
    {
        period.EnsureOpen();
        if (!PayrollMath.IsValidDaysWorked(days))
            throw new DomainException(DomainError.InvalidDaysWorked, "Kun 0–31 oralig'ida, 0,5 qadam bilan bo'lishi kerak.");
        if (line.DaysWorked == days)
            return;
        Log("PayrollLine", line.Id, "DaysWorked", NumberText.Days(line.DaysWorked), NumberText.Days(days), comment);
        line.DaysWorked = days;
    }

    /// <summary>R9 + R1: qatordagi Oklad — shu oy nusxasi va xodim kartasi yangilanadi.</summary>
    public void SetMonthlySalary(PayrollPeriod period, PayrollLine line, Employee employee, long salary)
    {
        period.EnsureOpen();
        EnsureAmount(salary, allowZero: true);
        if (line.MonthlySalary == salary && employee.MonthlySalary == salary)
            return;

        Log("PayrollLine", line.Id, "MonthlySalary", NumberText.Money(line.MonthlySalary), NumberText.Money(salary));
        line.MonthlySalary = salary;
        if (employee.MonthlySalary != salary)
            Log("Employee", employee.Id, "MonthlySalary", NumberText.Money(employee.MonthlySalary), NumberText.Money(salary));
        employee.SetMonthlySalary(salary, settings.DaysInMonth);
        employee.UpdatedAt = Now;

        if (!employee.DailyRateIsManual && line.DailyRate != employee.DailyRate)
        {
            Log("PayrollLine", line.Id, "DailyRate", NumberText.Money(line.DailyRate), NumberText.Money(employee.DailyRate), "avtomatik (÷" + settings.DaysInMonth + ")");
            line.DailyRate = employee.DailyRate;
        }
    }

    /// <summary>R9 + R1: Kunlik qo'lda — DailyRateIsManual = true.</summary>
    public void SetDailyRate(PayrollPeriod period, PayrollLine line, Employee employee, long dailyRate)
    {
        period.EnsureOpen();
        EnsureAmount(dailyRate, allowZero: true);
        if (line.DailyRate == dailyRate && employee.DailyRate == dailyRate && employee.DailyRateIsManual)
            return;

        Log("PayrollLine", line.Id, "DailyRate", NumberText.Money(line.DailyRate), NumberText.Money(dailyRate), "qo'lda");
        line.DailyRate = dailyRate;
        if (employee.DailyRate != dailyRate)
            Log("Employee", employee.Id, "DailyRate", NumberText.Money(employee.DailyRate), NumberText.Money(dailyRate), "qo'lda");
        employee.SetDailyRateManual(dailyRate);
        employee.UpdatedAt = Now;
    }

    /// <summary>Kunlikni qayta avtomatik (Oklad ÷ DaysInMonth) qilish.</summary>
    public void ResetDailyRate(PayrollPeriod period, PayrollLine line, Employee employee)
    {
        period.EnsureOpen();
        employee.ResetDailyRateToAuto(settings.DaysInMonth);
        employee.UpdatedAt = Now;
        Log("Employee", employee.Id, "DailyRateIsManual", "true", "false");
        if (line.DailyRate != employee.DailyRate)
        {
            Log("PayrollLine", line.Id, "DailyRate", NumberText.Money(line.DailyRate), NumberText.Money(employee.DailyRate), "avtomatik");
            line.DailyRate = employee.DailyRate;
        }
    }

    public void SetNote(PayrollPeriod period, PayrollLine line, string? note)
    {
        period.EnsureOpen();
        line.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }

    // ---------- Avanslar ----------

    /// <param name="id">Klient idempotentlik kaliti (server, B4 3a); null — yangi Guid.</param>
    public Advance AddAdvance(PayrollPeriod period, PayrollLine line, DateOnly date, long amount, string? note, Guid? id = null)
    {
        period.EnsureOpen();
        if (amount <= 0)
            throw new DomainException(DomainError.InvalidAmount, "Avans summasi 0 dan katta bo'lishi kerak.");

        var advance = new Advance
        {
            Id = id ?? Guid.NewGuid(),
            PayrollLineId = line.Id,
            Date = date,
            Amount = amount,
            Kind = AdvanceKind.Cash,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAt = Now,
        };
        line.Advances.Add(advance);
        Log("Advance", advance.Id, "Amount", null, NumberText.Money(amount), $"qo'shildi {date:dd.MM.yyyy}");
        return advance;
    }

    public void RemoveAdvance(PayrollPeriod period, PayrollLine line, Advance advance)
    {
        period.EnsureOpen();
        if (advance.Kind == AdvanceKind.CarryOverDebt)
            throw new DomainException(DomainError.CarryOverReadOnly,
                "O'tgan oydan qarz yozuvini o'chirib bo'lmaydi — manba oyni qayta oching.");
        if (line.Advances.Remove(advance))
            Log("Advance", advance.Id, "Amount", NumberText.Money(advance.Amount), null, $"o'chirildi {advance.Date:dd.MM.yyyy}");
    }

    /// <summary>H2: avans summasini almashtirish (Excel importi qayta yuklanganda — o'sha yozuv yangilanadi, ikkinchisi qo'shilmaydi).</summary>
    public void SetAdvanceAmount(PayrollPeriod period, Advance advance, long amount, string? comment = null)
    {
        period.EnsureOpen();
        if (advance.Kind == AdvanceKind.CarryOverDebt)
            throw new DomainException(DomainError.CarryOverReadOnly,
                "O'tgan oydan qarz yozuvini o'zgartirib bo'lmaydi — manba oyni qayta oching.");
        if (amount <= 0)
            throw new DomainException(DomainError.InvalidAmount, "Avans summasi 0 dan katta bo'lishi kerak.");
        if (advance.Amount == amount)
            return;
        Log("Advance", advance.Id, "Amount", NumberText.Money(advance.Amount), NumberText.Money(amount),
            string.IsNullOrWhiteSpace(comment) ? $"{advance.Date:dd.MM.yyyy}" : $"{advance.Date:dd.MM.yyyy} — {comment}");
        advance.Amount = amount;
    }

    // ---------- Qator qo'shish / olib tashlash ----------

    public PayrollLine AddLine(PayrollPeriod period, Employee employee)
    {
        period.EnsureOpen();
        if (period.FindLine(employee.Id) is not null)
            throw new DomainException(DomainError.LineExists, $"{employee.FullName} bu oyda allaqachon bor.", employee.FullName);
        var line = NewLine(period, employee);
        period.Lines.Add(line);
        Log("PayrollLine", line.Id, "Added", null, employee.FullName, period.Key.DisplayName);
        return line;
    }

    /// <summary>R10: faqat qator bo'sh bo'lsa (<see cref="CanRemoveLine"/>).</summary>
    public void RemoveLine(PayrollPeriod period, PayrollLine line)
    {
        period.EnsureOpen();
        if (!CanRemoveLine(line))
            throw new DomainException(DomainError.LineNotEmpty,
                "Qatorda kun, ishlangan soat, summa yoki avans bor — oydan olib tashlab bo'lmaydi.");
        period.Lines.Remove(line);
        Log("PayrollLine", line.Id, "Removed", line.Employee?.FullName, null, period.Key.DisplayName);
    }

    /// <summary>
    /// R10: kun 0 va avans yo'q. Jadvalli qatorda (H9) kun ishlatilmaydi — pul/davomat Jami va ishlangan daqiqada (B4 2c):
    /// ular ham 0 bo'lishi kerak, aks holda hisoblangan oylik jim yo'qolardi.
    /// </summary>
    public static bool CanRemoveLine(PayrollLine line) =>
        line.DaysWorked == 0 && line.Total == 0 && line.WorkedMinutes == 0 && line.Advances.Count == 0;

    /// <summary>
    /// 5.4: xodimning tarixi bor (o'chirib bo'lmaydi — faqat nofaol): yopiq oyda qatori bor, yoki biror qatorida kun / ishlangan
    /// soat / avans bor, yoki davomat voqeasi bor. Tarixsiz xodim o'chiriladi (ochiq oylardagi bo'sh qatorlari bilan).
    /// </summary>
    public static bool EmployeeHasHistory(IEnumerable<PayrollPeriod> periods, Guid employeeId, bool hasAttendance) =>
        hasAttendance || periods.Any(p => p.FindLine(employeeId) is { } line
                                          && (p.IsClosed || line.DaysWorked > 0 || line.WorkedMinutes > 0 || line.Advances.Count > 0));

    // ---------- Xodimlar ----------

    public Employee CreateEmployee(string fullName, long monthlySalary, long? dailyRate = null, string? note = null)
    {
        var name = NormalizeName(fullName);
        var employee = new Employee
        {
            FullName = name,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        employee.SetMonthlySalary(monthlySalary, settings.DaysInMonth);
        if (dailyRate is { } manual && manual != employee.DailyRate)
            employee.SetDailyRateManual(manual);
        Log("Employee", employee.Id, "Created", null, name);
        return employee;
    }

    public void RenameEmployee(Employee employee, string fullName)
    {
        var name = NormalizeName(fullName);
        if (employee.FullName == name)
            return;
        Log("Employee", employee.Id, "FullName", employee.FullName, name);
        employee.FullName = name;
        employee.UpdatedAt = Now;
    }

    /// <summary>Xodim kartasidan Oklad (faqat kelgusi oylar uchun).</summary>
    public void SetEmployeeSalary(Employee employee, long salary)
    {
        EnsureAmount(salary, allowZero: true);
        if (employee.MonthlySalary == salary)
            return;
        Log("Employee", employee.Id, "MonthlySalary", NumberText.Money(employee.MonthlySalary), NumberText.Money(salary));
        employee.SetMonthlySalary(salary, settings.DaysInMonth);
        employee.UpdatedAt = Now;
    }

    public void SetEmployeeDailyRate(Employee employee, long dailyRate)
    {
        EnsureAmount(dailyRate, allowZero: true);
        if (employee.DailyRate == dailyRate && employee.DailyRateIsManual)
            return;
        Log("Employee", employee.Id, "DailyRate", NumberText.Money(employee.DailyRate), NumberText.Money(dailyRate), "qo'lda");
        employee.SetDailyRateManual(dailyRate);
        employee.UpdatedAt = Now;
    }

    /// <summary>
    /// 0.3.4 (R9 + R1): Xodimlar kartasidan Oklad — karta va xodimning BARCHA ochiq oylardagi qatorlari, qatordagi tahrir
    /// (<see cref="SetMonthlySalary"/>) bilan bir xil: kunlik qo'lda bo'lmasa — Oklad ÷ N avtomatik, Jami qayta hisoblanadi, audit
    /// «Oylik qatori · Oklad». Yopiq oylar o'zgarmaydi; ochiq oyda qatori yo'q — faqat karta.
    /// </summary>
    public void SetEmployeeSalary(Employee employee, long salary, IEnumerable<PayrollPeriod> periods)
    {
        var open = OpenLines(employee, periods);
        if (open.Count == 0)
            SetEmployeeSalary(employee, salary);
        foreach (var (period, line) in open)
            SetMonthlySalary(period, line, employee, salary);
    }

    /// <summary>0.3.4 (R9 + R1): kartadan qo'lda Kunlik — karta va BARCHA ochiq oylardagi qatorlari (<see cref="SetDailyRate"/> kabi).</summary>
    public void SetEmployeeDailyRate(Employee employee, long dailyRate, IEnumerable<PayrollPeriod> periods)
    {
        var open = OpenLines(employee, periods);
        if (open.Count == 0)
            SetEmployeeDailyRate(employee, dailyRate);
        foreach (var (period, line) in open)
            SetDailyRate(period, line, employee, dailyRate);
    }

    private static List<(PayrollPeriod Period, PayrollLine Line)> OpenLines(Employee employee, IEnumerable<PayrollPeriod> periods) =>
        periods.Where(p => !p.IsClosed).Select(p => (Period: p, Line: p.FindLine(employee.Id)))
            .Where(x => x.Line is not null).Select(x => (x.Period, x.Line!)).ToList();

    // ---------- Tarmoqlar (3.9) ----------

    /// <summary>Xodim tarmog'i: karta va ochiq oylardagi qatorlar (R9 kabi); yopiq oylar o'zgarmaydi.</summary>
    public void SetEmployeeBranch(Employee employee, Branch? branch, IEnumerable<PayrollPeriod> periods, Func<Guid?, string?> branchName)
    {
        var id = branch?.Id;
        if (employee.BranchId != id)
        {
            Log("Employee", employee.Id, "Branch", branchName(employee.BranchId), branch?.Name);
            employee.BranchId = id;
            employee.UpdatedAt = Now;
        }
        foreach (var period in periods.Where(p => !p.IsClosed))
        {
            if (period.FindLine(employee.Id) is { } line && line.BranchId != id)
            {
                Log("PayrollLine", line.Id, "Branch", branchName(line.BranchId), branch?.Name, period.Key.DisplayName);
                line.BranchId = id;
            }
        }
    }

    public Branch CreateBranch(string name, int sortOrder)
    {
        var branch = new Branch { Name = NormalizeName(name), SortOrder = sortOrder };
        Log("Branch", branch.Id, "Created", null, branch.Name);
        return branch;
    }

    public void RenameBranch(Branch branch, string name)
    {
        var normalized = NormalizeName(name);
        if (branch.Name == normalized)
            return;
        Log("Branch", branch.Id, "Name", branch.Name, normalized);
        branch.Name = normalized;
    }

    public void SetBranchActive(Branch branch, bool active)
    {
        if (branch.IsActive == active)
            return;
        Log("Branch", branch.Id, "IsActive", branch.IsActive.ToString(), active.ToString());
        branch.IsActive = active;
    }

    /// <summary>Faqat xodimi ham, oylarda qatori ham bo'lmasa.</summary>
    public void EnsureBranchUnused(Branch branch, IEnumerable<Employee> employees, IEnumerable<PayrollPeriod> periods)
    {
        if (employees.Any(e => e.BranchId == branch.Id) || periods.Any(p => p.Lines.Any(l => l.BranchId == branch.Id)))
            throw new DomainException(DomainError.BranchInUse, $"{branch.Name}: xodimlari bor — faqat nofaol qilish mumkin.", branch.Name);
        Log("Branch", branch.Id, "Deleted", branch.Name, null);
    }

    public void SetEmployeeActive(Employee employee, bool active)
    {
        if (employee.IsActive == active)
            return;
        Log("Employee", employee.Id, "IsActive", employee.IsActive.ToString(), active.ToString(), active ? "faol qilindi" : "nofaol qilindi");
        employee.IsActive = active;
        employee.UpdatedAt = Now;
    }

    private static string NormalizeName(string fullName)
    {
        var name = fullName?.Trim() ?? "";
        if (name.Length == 0)
            throw new DomainException(DomainError.EmptyName, "Ism bo'sh bo'lmasligi kerak.");
        return name.Length > 100 ? name[..100] : name;
    }

    private static void EnsureAmount(long value, bool allowZero)
    {
        if (value < 0 || (!allowZero && value == 0))
            throw new DomainException(DomainError.InvalidAmount, "Summa noto'g'ri.");
    }

    public void Log(string entity, Guid id, string field, string? oldValue, string? newValue, string? comment = null) =>
        Audit.Add(new AuditEntry
        {
            At = Now,
            Entity = entity,
            EntityId = id,
            Field = field,
            OldValue = oldValue,
            NewValue = newValue,
            Comment = comment,
        });
}
