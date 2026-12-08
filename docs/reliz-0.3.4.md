# Reliz 0.3.4 (B4) — 0.3.3 ga nisbatan

0.3.3 interfeys orqali e2e sinovida (sinov kompyuteri, 5000-server) topilgan kamchiliklar tuzatildi: bir kompyuterdan qayta ulanish
dublikat kalit yaratardi, bir kompyuterda ikki agent ishlab ketardi, yangi xodim tabeli 1000001 bo'lardi, Xodimlar'da kiritilgan
oklad ochiq oyga o'tmasdi. **Server migratsiyasi bor:** `ApiKeyMachineId` (`ApiKeys.MachineId`, nullable, faqat ustun qo'shiladi).
Desktop, agent va server birga yangilanadi; APK o'zgarmagan.

| Xususiyat | Qism | Hujjat |
|---|---|---|
| Qayta ulanish dublikatsiz: JOIN'da kompyuter identifikatori (xesh; desktop — MachineGuid + Windows foydalanuvchisi, agent — MachineGuid). Server shu o'rnatma + tur + kompyuterning eski faol kalitini (identifikatorsiz eski kalit — nom bo'yicha) bekor qiladi; audit `ApiKey · Replaced` | Contracts, Core, Server, Client, Data/Sync | api-v2 (Join) |
| Bitta kompyuterda bitta agent (papkadan mustaqil); takror ishga tushirish ishlab turgan agentning «Sozlamalar…»ini ochadi; oddiy agent ishlayotganda `--install-service` rad etiladi | Agent | agent.md |
| Agent serverga ulanmagan bo'lsa «Sozlamalar → Server» o'zi ochiladi; 401 — «Server kaliti bekor qilingan … qaytadan ulaning» | Agent | agent.md |
| `agent.secrets`: xizmat traydagi yangi kalitni eski nusxasi bilan ustidan yozmaydi (yozuv fayl holatidan) | Data/Agent | — |
| Avtomatik tabel — 1..999 999 dagi eng kattasi + 1, kompyuterdan mustaqil (Xodimlar va Excel importi bir qoida) | Server | api-v2 |
| Xodim kartasidagi Oklad/qo'lda Kunlik — karta va barcha ochiq oy qatorlari (yopiq oy o'zgarmaydi) | Core, Server | TZ R9 |
| «Kompyuterlar»: onlayn/oflayn (3 daqiqa; hub ulanishi ham hisoblanadi), JOIN'dan keyin, kalit birinchi marta yoki 3 daqiqadan ortiq jimlikdan keyin ko'ringanda va sahifaga qaytganda o'zi yangilanadi | Server, Desktop | — |
| Yo'l-ko'rsatma matnlari: «Kompyuter uchun kod», «Agent uchun kod», «Sozlamalar → Telefonlar»; agentda «tabel 0 dan» olib tashlandi | Desktop, Agent | — |

Yangilashdan keyin: eski (0.3.3 gacha) kalitlarda identifikator yo'q — birinchi qayta ulanishda nom bo'yicha almashtiriladi; ulanib
turgan kompyuterlar qayta ulanmaydi. Ma'lum qoldiq: «Faqat xodimlar» Excel importi mavjud xodim okladini faqat kartaga yozadi (0.3.5).
0.3.3 tarkibi — `docs/reliz-0.3.3.md`. Mijozga 0.3.4 o'rnatiladi.
