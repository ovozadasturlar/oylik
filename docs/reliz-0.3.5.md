# Reliz 0.3.5 (B4) — 0.3.4 ga nisbatan

0.3.4 dan keyingi foydalanuvchi sinovida «Kompyuterlar»da bir xil nomli to'rt qator (2 faol + 2 bekor qilingan) va «Telefonlar»da ikki
faol «Qorovul-1» chalkashtirdi. **Server migratsiyasi bor:** `DeviceHardwareId` (`Devices.HardwareId`, nullable, faqat ustun qo'shiladi).
Server, desktop va APK (v13) yangilanadi; agent o'zgarmagan.

| Xususiyat | Qism | Hujjat |
|---|---|---|
| Telefon shu telefondan qayta bog'lansa (qayta o'rnatish ham) eski qatori uziladi: `HardwareId` — ANDROID_ID xeshi; faqat shu o'rnatmada, nom bo'yicha emas; audit `Device · Replaced`; merge'da saqlanadi | Contracts, Server, Mobile (v13) | api-v2 |
| «Kompyuterlar»: faqat faol kalitlar; bekor qilinganlar — yig'ilgan «Bekor qilinganlar · N». «Telefonlar»: faqat faol; uzilganlar — «Uzilganlar · N» | Desktop | — |
| Terminal qatorlari (agent terminali, «Terminal (ko'chirilgan)») «Telefonlar»da ko'rinmaydi va u yerdan uzilmaydi (409); Davomat manba nomi o'zgarmaydi | Contracts, Server, Desktop | api-v2 |
| Chap menyuda belgilar qaytdi — v1 dagi aynan o'sha belgilar (Bugun — eshik), chizig'i band matni rangida (faol/yorug'/qorong'i) | Desktop | — |
| Telefonni «Uzish» auditga yoziladi (`Device · Deactivated` — kim, kompyuter, IP; faqat faoldan uzilganda, takror bosish yozuv bermaydi). Audit sahifasida telefon va kompyuter kaliti voqealari 3 tilda tushunarli ibora (avval xom nom, kalit bekor qilinishi esa noto'g'ri «Seans yopildi») | Server, Desktop | — |
| Davomat «Tasdiqlash kerak»: har juftsiz voqea uchun qo'shish oralig'i (juftlash chegarasi bilan bir xil) va oraliq ichidagi taklif (smena boshi/oxiri yoki 08:00/18:00); oraliqdan tashqari vaqt yozilmaydi, hal bo'lgan voqeani qayta bosish yangi voqea qo'shmaydi — Keldi→Ketdi→Keldi aylanishi yo'q. A1–A12 o'zgarmagan | Contracts, Core, Server, Desktop | api-v2 |

Yangilashdan keyin: v12 va eski APK identifikator yubormaydi — ularning eski qatorlari o'zi almashmaydi (bir marta qo'lda «Uzish»);
v13 bilan qayta bog'langan telefon keyin dublikat yaratmaydi. Telefon zavod sozlamalariga qaytarilsa identifikator o'zgaradi — eski
qator qo'lda uziladi. 0.3.4 tarkibi — `docs/reliz-0.3.4.md`. Mijozga 0.3.5 o'rnatiladi.
