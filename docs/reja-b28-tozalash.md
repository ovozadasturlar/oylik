# B2.8 — eski qobiqni olib tashlash (reja, `oy` tasdig'iga)

Maqsad: `Oylik.exe` faqat v2 (server-markaziy) — Desktop `Oylik.Data`, EF Core va SQLite'ga bog'lanmaydi. Ijro — `oy-exe`;
agent (`src/Oylik.Agent`, `src/Oylik.Data/Agent`) — `oy-agent`; Contracts — `oy`.

## 0. Hal qilinishi kerak bo'lgan savollar (`oy`)

1. **Mavjud o'rnatma yangilanganda** (`oylik.db` bor, `server.json` yo'q). B2.8 exe eski bazani o'qiy olmaydi.
   - Taklif: **reliz tartibi** — avval B2.7 versiya (eski qobiqda «Yangi rejimga o'tish»), mijoz o'tadi, keyin B2.8.
   - Zaxira yo'li: B2.8 exe shunday holatda yangi o'rnatish ekranini ogohlantirish bilan ochadi: «eski baza topildi — avval
     import-legacy». Ulangach `oylik.db` `backups\pre-v2-…` ga ko'chiriladi (V2Switch.MoveDatabase Data'siz qoladi).
   - Manzil va kalitni eski bazadan o'qib bo'lmaydi, shuning uchun JOIN kodi bilan qayta ulaniladi.
2. **`--export-legacy`** (import-legacy uchun JSON) EF, migratsiyalar va `LegacyExporter`ni talab qiladi.
   - Taklif: alohida konsol vosita `tools/Oylik.LegacyExport` (Data'ga bog'langan; publish — bitta exe).
   - `docs/otkazish-b.md` va `api-v2.md` dagi buyruq yangilanadi.
   - Muqobil: eski exe saqlanadi (qaytarish yo'li baribir kerak).
3. **Serverdagi eski sinxron endpointlar** (`Oylik:LegacyDesktopSync`, `Endpoints.cs` dagi desktop sync, `ServerDb.Payroll`).
   - Taklif: B2.8 da tegilmaydi. Mijoz to'liq o'tgach alohida bosqichda olib tashlanadi; unda `Oylik.Legacy/Sync/ServerSync` (B2.8c dan keyin)
     va Server.Tests dagi `DesktopSyncTests`, `MultiSiteSyncTests`, `NewServerRepushTests` ham ketadi.
4. **`Oylik.Data` taqdiri.** Agent hali `AppPaths`, `SecretProtector`, `Data.Sync` (ServerClient/Connection/Discovery/Realtime)
   va `Data.Terminal.HikTerminalClient` ni ishlatadi, shuning uchun loyiha butunlay o'chmaydi.
   - Taklif: B2.8 da faqat **Desktop → Data bog'lanishi uziladi**; Data'dan desktopgagina tegishlilar olib tashlanadi (§2).
   - Agentni `Oylik.Client` ga o'tkazish — `oy-agent` vazifasi, keyin (Data.Sync va Client.Connection — dublikat).

## 1. Desktop'dan ketadi (`src/Oylik.Desktop`)

- **Eski qobiq ViewModel'lari:**
  - `ViewModels/*`: Main, Login, Payroll, PayrollRow, PayrollAttendance, Employees, Attendance, Schedule, AssignSchedule,
    BranchFilter, PageViewModels, DialogViewModels, FaceEnroll;
  - `Settings*ViewModel` (Server, Join, Roles, Branches, Terminal).
- **Eski oynalar:**
  - `Views/*`: MainWindow, PayrollView, EmployeesView, AttendanceView, PeriodsView, AuditView, SettingsView, AdvancesWindow,
    ImportWindow, NewEmployeeWindow, ScheduleEditWindow, AssignScheduleWindow, BranchFilterBar, PageViews, PairingQrWindow,
    NativeWindowIcon.
- **Servislar:** `Services/SyncService.cs`, `TerminalService.cs`, `Permissions.cs` (v2 da rol serverda),
  `V2Switch.cs` (MoveDatabase qismi — §0.1 qarorga ko'ra Data'siz ko'rinishda qolishi mumkin).
- **App/Program:**
  - `App.axaml.cs` dagi eski yo'l (PayrollService, AppPaths, `--snapshot --seed` eski snapshot, `TakeSnapshotsAsync`);
  - `Program.cs` dagi `--export-legacy` (→ §0.2);
  - `DesktopHome.Prepare` dagi AppPaths qismi.
- **csproj:** `Oylik.Data` ProjectReference; EF/Sqlite paketlari (bevosita bo'lsa).
- **Strings.cs:** faqat eski qobiqda ishlatilgan kalitlar (test bilan topiladi — §4).

**Qoladi** (v2 ishlatadi; `V2/` ga yoki `Shared/` ga ko'chiriladi):
- `Services/Dialogs.cs`, `Services/FacePhoto.cs`, `Services/Payslips/*`
  (PayslipModel, PayslipDocument, PdfText, WindowsShell — PayslipBuilder bu yerda: Data turlariga bog'liq qismi
  `V2Payslips` ga almashtiriladi);
- `Views/Converters.cs`, `DialogWindow.cs`, `GridEditing.cs`, `Palette.cs`, `PayslipPreviewWindow.cs`, `AppIcon.cs`,
  `ScreenFit.cs`;
- `ViewModels/GridRowViewModel.cs`, `Styles/AppStyles.axaml`.

## 2. `Oylik.Data` dan ketadi (desktopgagina tegishli) — B2.8c: `src/Oylik.Legacy` ga ko'chdi

To'liq o'chirib bo'lmadi: eski sinxron endpointlar testlari (`ServerSync` orqali, §0.3), topologiya testi va import-legacy
testlari eski desktop stekini ishlatadi. Qaror (`oy`): eski stek publish qilinmaydigan `src/Oylik.Legacy` loyihasiga.

- **`Oylik.Legacy` tarkibi:** `PayrollService*.cs` (7), `OylikDbContext.cs`, `Migrations/` (27; ID'lar o'zgarmagan, nomlar fazosi
  `Oylik.Legacy.Migrations`), `BackupService.cs`, `UiPreferences.cs`, `Excel/` (importer/exporter), `Sync/ServerSync.cs`,
  `Export/LegacyExporter.cs`. Paketlar: EF Sqlite, EF Design, ClosedXML.
- **Unga bog'lanadi faqat:** `tools/Oylik.LegacyExport`, `Oylik.Core.Tests` (eski desktop mantig'i), `Oylik.Server.Tests`
  (eski protokol, import-legacy, topologiya), `Oylik.Desktop.Tests` (Client va eski Excel importi solishtiruvi).
- **`Oylik.Data` da qoladi (agentga):** `AppPaths`, `SecretProtector`, `Sync/` (ServerClient, ServerConnection, ServerDiscovery,
  RealtimeChannel, LanAddress, `RemoteEmployee` — alohida faylga ajratildi), `Terminal/`, `Agent/`. EF Sqlite — agent.db uchun.
- **ArchitectureTests:** `Legacy_stack_lives_only_in_Oylik_Legacy`, `Shipped_projects_never_reference_Oylik_Legacy`
  (Desktop/Agent/Server/Client — IL, deps.json, csproj; agent deps'da ClosedXML yo'q); Desktop manbasida `Oylik.Legacy` yo'q.
- Eski bazaga yangi migratsiya qo'shilmaydi; zarurat bo'lsa `-p src/Oylik.Legacy -s src/Oylik.Legacy --context OylikDbContext`.
  CLAUDE.md dagi migratsiya qatori — `oy` yangilaydi.
- `AgentStore`/`AgentAttendance` dagi izohlar (`PayrollService` nomi) — `oy-agent`.

**Keyingi bosqich (mijoz to'liq v2 ga o'tgach):** eski sinxron endpointlar va `DesktopSyncTests`/`MultiSiteSyncTests`/
`NewServerRepushTests` olib tashlanadi; `ClientTopologyTests` v2 klient bilan qayta yoziladi; `Oylik.Legacy` dan faqat eksport
uchun minimal (DbContext, Migrations, LegacyExporter) qoladi yoki vosita ichiga ko'chadi. Core.Tests Data testlari (DataTests,
BranchTests, EmployeeDelete, RolePin, ScheduleData, AttendanceData, ServerAddressMigration) shu paytda — har stsenariy uchun
Server.Tests dagi mos test jadvali bilan — olib tashlanadi.

## 3. Testlar

- **Desktop.Tests — o'chadi** (eski qobiq):
  - DayDetailLayout, EmployeeDeleteUi, EmployeesColumns, EmployeesEditing, GridRefreshDuringEdit, GridRowSelection;
  - JoinSettings, PayModeCombo, PayrollColumns, PayrollEditing, Payslip (v2 — V2PayslipTests), PeriodAction;
  - RealtimeSettings, Roles, ScheduleEditLayout, ScheduleRate, SettingsPolicyLayout, SyncLoop, SyncStatus;
  - TerminalViaServer, UiFlow, AppClock (tekshiriladi), V2Switch.
- **Desktop.Tests — o'zgaradi:**
  - `LocalizationTests` — PayrollService'li snapshot qismi DemoServer/TestServer ga;
  - `V2ShellTests` — DesktopHome.Prepare'dan AppPaths.
- **Qoladi:** Agent* (oy-agent'niki), V2*, AppIcon, ConfirmDefaultNo, QrLanAddress.
- **Core.Tests — Data'ga bog'liqlar:** DataTests, BranchTests, EmployeeDelete, RolePin, ScheduleData, AttendanceData,
  ServerAddressMigration.
  - O'chirishdan OLDIN har stsenariy uchun Server.Tests da (PayrollWorkspace/v2 endpoint) mos test borligi
    jadvalga yoziladi; yo'qlari serverga ko'chiriladi. Core qoidalar testlari (A, R, H) o'zgarmaydi.
  - AgentBridge/AgentLock — agentniki, qoladi.
- **ArchitectureTests — yangi/kuchaytirilgan:**
  - Desktop csproj'da `Oylik.Data`, `Microsoft.EntityFrameworkCore*`, `Microsoft.Data.Sqlite` yo'q
    (tranzitiv ham — `deps.json` / assembly references bo'yicha);
  - Desktop manbalarida «Oylik.Data», «PayrollService», «AppPaths», «OylikDbContext» yo'q
    (hozir faqat `V2/` uchun — butun Desktop'ga kengayadi);
  - Desktop assembly'si `Oylik.Data.dll` ni yuklamaydi (publish papkasida yo'q).

## 4. Dev vositalar

- `Oylik.exe --snapshot --seed` (eski, lokal baza) ketadi. Snapshot faqat
  `dotnet run --project tools/Oylik.DemoServer -- [--seed] --snapshot <papka> [--setup]`.
  CLAUDE.md dagi «UI'ni ko'rish» qatori shu bilan almashtiriladi (`oy`).
- `memory/video-maker` demo baza yo'li DemoServer `--now` bilan (allaqachon bor).
- **Strings tozalash:** test «har kalit Desktop manbalarida (`Strings.X` yoki `{r:T X}`) ishlatiladi» → ishlatilmaganlar o'chadi.

## 5. Tartib (har biri alohida hisobot va commit)

1. **B2.8a** — §0 qarorlari; LegacyExport vositasi (agar tasdiqlansa) va `otkazish-b.md` yangilanishi.
2. **B2.8b** — Desktop: eski qobiq fayllari, App/Program yo'li, csproj; qolgan umumiy fayllar `V2/`/`Shared/` ga;
   ArchitectureTests kengaytiriladi.
3. **B2.8c** — Data: PayrollService/EF/Migrations/Backup/Excel/UiPreferences; Core.Tests xaritasi va ko'chirilgan
   testlar.
4. **B2.8d** — Strings tozalash testi; desktop publish o'lchami va ishga tushish (`publish/` ga yozmasdan, scratch'da).
5. To'liq suite — `oy`.

**Xavf:** mijoz hali eski qobiqda (§0.1). B2.8 relizi faqat mijoz v2 ga o'tib, import-legacy solishtiruvi to'g'ri chiqqandan
keyin.
