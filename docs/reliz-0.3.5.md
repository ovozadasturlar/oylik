# Reliz 0.3.5 (B4) — 0.3.4 ga nisbatan

0.3.4 dan keyingi foydalanuvchi sinovida «Kompyuterlar»da bir xil nomli to'rt qator (2 faol + 2 bekor qilingan) va «Telefonlar»da ikki
faol «Qorovul-1» chalkashtirdi. **Server migratsiyasi bor:** `DeviceHardwareId` (`Devices.HardwareId`, nullable, faqat ustun qo'shiladi).
Server, desktop, agent va APK (v14) yangilanadi. Eski ma'lumotsiz o'tish (manba — terminal) — `docs/toza-ornatish.md`.

| Xususiyat | Qism | Hujjat |
|---|---|---|
| Bitta telefon — bitta qator: shu telefondan qayta bog'lash (qayta o'rnatish ham) yangi qator ochmaydi — o'sha qator yangi token va nom bilan qayta faollashadi (voqealar manbasi o'sha); topish — telefon identifikatori (ANDROID_ID xeshi) yoki telefonda qolgan eski token; nom bo'yicha emas; v14 eski telefon qatoriga identifikatorini o'zi yozadi; audit `Device · Rebound` | Contracts, Server, Mobile (v13) | api-v2 |
| «Kompyuterlar»: faqat faol kalitlar; bekor qilinganlar — yig'ilgan «Bekor qilinganlar · N». «Telefonlar»: faqat faol; uzilganlar — «Uzilganlar · N» | Desktop | — |
| Terminal qatorlari (agent terminali, «Terminal (ko'chirilgan)») «Telefonlar»da ko'rinmaydi va u yerdan uzilmaydi (409); Davomat manba nomi o'zgarmaydi | Contracts, Server, Desktop | api-v2 |
| Chap menyuda belgilar qaytdi — v1 dagi aynan o'sha belgilar (Bugun — eshik), chizig'i band matni rangida (faol/yorug'/qorong'i) | Desktop | — |
| Telefonni «Uzish» auditga yoziladi (`Device · Deactivated` — kim, kompyuter, IP; faqat faoldan uzilganda, takror bosish yozuv bermaydi). Audit sahifasida telefon va kompyuter kaliti voqealari 3 tilda tushunarli ibora (avval xom nom, kalit bekor qilinishi esa noto'g'ri «Seans yopildi») | Server, Desktop | — |
| Davomat «Tasdiqlash kerak»: har juftsiz voqea uchun qo'shish oralig'i (juftlash chegarasi bilan bir xil) va oraliq ichidagi taklif (smena boshi/oxiri yoki 08:00/18:00); oraliqdan tashqari vaqt yozilmaydi, hal bo'lgan voqeani qayta bosish yangi voqea qo'shmaydi — Keldi→Ketdi→Keldi aylanishi yo'q. A1–A12 o'zgarmagan | Contracts, Core, Server, Desktop | api-v2 |
| Agent terminaldagi yuzlarni saqlaydi: birinchi yozuvda yuzi bor odamga yuz qayta yuklanmaydi; terminalda shu raqamda BOSHQA odam (yuzli, ismi mos emas, dastur yozmagan) bo'lsa — yozilmaydi, o'chirilmaydi, yuzi xodimga ko'chirilmaydi, terminal holatida «tabel N: terminaldagi ism boshqa — tegilmadi». Dasturda ism o'zgarsa terminalda ham o'zgaradi (yuz joyida; terminal ismni qisqartirsa ham). «Xodimlarni qayta yozish» — ongli ustidan yozish | Agent | agent |
| Toza o'rnatma: bo'sh o'rnatmaga yangi agent ulanib, «Davom et» bilan xodimlarni (raqam + ism) terminaldan oladi, yuzlar terminalda joyida qoladi, faqat belgilangan kunlar tanishlari — qabul testi bilan | Agent | toza-ornatish |
| Agent uzoq to'xtasa yoki terminal tarmoqdan uzilsa oradagi tanishlar yo'qolmaydi: o'qish oynasi oxirgi muvaffaqiyatli o'qishdan beri (+1 soat, 35 kungacha); undan uzoq bo'lsa terminal holatida «N kun uzilish — <sana> dan oldingi tanishlar o'qilmadi» (7 kun) | Agent | agent |
| Agent: `agent.json` avvaldan bo'lsa ham eski agent bazasidagi o'qish joyi (kursor) va yo'q terminal paroli ko'chadi — terminal tarixi qayta yuborilmaydi; terminal ro'yxatdan o'chirilib qayta qo'shilsa (o'sha qurilma) davom etadi | Agent | agent |
| Ism solishtirish (birlashtirish tekshiruvi): harf, bo'shliq, apostrof turlari, o'zbek kirill↔lotin, «ye/e» va «iy/i» imlo farqi, so'z tartibi farq qilmaydi; q/k, x/h, o'/u — boshqa ism | Core, Server | — |
| O'chirilgan xodimning tabel raqami qayta berilmaydi (avtomatik, qo'lda — 409, Excel importi ham), terminal tanishi unga ham, boshqa xodimga ham tushmaydi; agent uni terminaldan yuzi bilan o'chira oladi | Server | — |
| Excel oyini qayta import qilish avansni ikkilantirmaydi: qatordagi «Excel'dan» avansi fayldagi summaga yangilanadi (0 — o'chadi, audit), qo'lda kiritilgan avansga tegilmaydi; avvalgi importlar qoldirgan takrorlar bittaga yig'iladi | Core, Server | — |
| TZ R9 o'zgardi: oklad/kunlik o'zgarishi faqat joriy kalendar oydan boshlab — kartada o'zgarsa joriy va keyingi ochiq oylar, o'tgan oy qatorida o'zgarsa faqat o'sha qator | TZ | TZ R9 |
| Oklad/kunlik (R9) va hisob usuli o'zgarishi faqat joriy oydan: kartada — karta va joriy hamda keyingi ochiq oylar; o'tgan oy qatorida — faqat o'sha qator; joriy oydan oldingi qayta ochilgan oy o'zgarmaydi; Excel oy importi — qatordagi tahrir kabi (o'tgan oy fayli kartaga tegmaydi); oy — o'rnatma zonasidagi sana | Core, Server, Desktop | TZ R9, PayMode |
| Excel importi xodimni ism kaliti bilan topadi (terminaldan lotin, Excel'da kirill — bitta xodim; so'z tartibi, apostrof farqsiz; q/k, x/h, o'/u — boshqa odam); bitta kalitga ikki xodim — bog'lanmaydi va yaratilmaydi, ogohlantirish | Server, Desktop | api-v2 |
| Avtomatik rejimdagi terminalda 2 daqiqa ichidagi ikkinchi yuz tanishi «Ketdi» bo'lib qolmaydi — o'tkaziladi (xodimning oxirgi voqeasi qaysi turda va manbadan bo'lsa ham) | Core, Server | TZ A10 |
| Kompyuter va agent ulanish kodini faqat Admin yaratadi (Buxgalter — 403, tushunarli matn); telefon kodi — Admin yoki Buxgalter | Server, Desktop | api-v2 |
| Agent xizmat sifatida ishlaganda (tray — alohida jarayon) Sozlamalar oynasi holatni har ochilishda bazadan qayta o'qiydi: xodimsiz o'rnatmada «Davom et» ko'rinadi; ulanish xizmat bilgan server ID bilan tekshiriladi | Agent | toza-ornatish |
| Terminaldan dastlabki import oynasi N kun oldingi sananing mahalliy 00:00 idan (o'sha soatdan emas) — kunduzgi xodimning birinchi juftlari teskari bo'lmaydi; tungi smena (yarim tunda ichkarida bo'lganlar) — qabulda Keldi vaqti bilan tekshiriladi | Agent | agent, toza-ornatish |
| Terminaldagi ism belgisi eskirganda (yuz olingan/yuklangandan keyin) ham xodimni qayta nomlash terminalga yetadi | Agent | agent |
| Server buyrug'i `admin revoke-keys` (`--dry-run` bilan): o'rnatmaning barcha kalitlari, telefonlari, sessiyalari va ochiq kodlari bekor qilinadi (audit, chiqishda faqat sonlar); `admin list` — faol telefonlar soni va agent oxirgi ko'rinishi | Server | server-postgres, toza-ornatish |

Yangilashdan keyin: telefon v14 ga ustidan yangilansa birinchi so'rovdayoq identifikatorini o'z qatoriga yozadi — keyingi qayta
bog'lash shu qatorni yangilaydi (qo'lda «Uzish» kerak emas). Telefon zavod sozlamalariga qaytarilsa identifikator o'zgaradi va
eski token ham yo'qoladi — yangi qator ochiladi, eskisi qo'lda uziladi. 0.3.4 tarkibi — `docs/reliz-0.3.4.md`. Mijozga 0.3.5 o'rnatiladi.

## Fayllar

| Fayl | sha256 | Manba commit |
|---|---|---|
| `oylik-server-20261209.tar.gz` (server tasviri) | `d2803d7907bc2a35ab592f56f471e747ba887f73845c0fe4a740501b5f8b7efc` | fe331bb |
| `Oylik.exe` (desktop) | `7b2f50f274575ad314b58277437bd39db670be97237c2660e35b290bc1e86dcb` | fe331bb |
| `OylikQorovul-1.0-v14.apk` | `616d58b382158ff4734792374d8523b904bd132267e6de05e397c9fb3d3d8673` | fe331bb |
| `Oylik.Agent.exe` (0.3.5.0) | `377f55896ab4fdf6614b797b2387667f3e20980d813f83154a947f466542e414` | 0db2979 |

fe331bb..0db2979 orasida `src` da faqat uchta agent fayli (`src/Oylik.Data/Agent`: AgentBridge, AgentSettingsModel, AgentStore)
o'zgargan — server, desktop va APK qayta yig'ilmagan. Teg `v0.3.5` — shu yozuv qo'shilgan commit.
