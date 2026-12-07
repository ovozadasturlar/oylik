# Reliz 0.3.3 (B4) — 0.3.2 ga nisbatan

0.3.2 (`v0.3.2`, `docs/reliz-0.3.2.md`) paket mashqida topilgan to'siq tuzatildi: texnik xizmat rejimida buxgalter yaqin
takrorni bekor qila olmasdi (503), yo'riqnoma §1.7 (4) esa buni aynan rejim yoqiq paytda talab qiladi. Ma'lumot bazasi
migratsiyasi yo'q; desktop, agent va APK o'zgarmagan.

| Xususiyat | Commit | Hujjat |
|---|---|---|
| Texnik rejim istisnosi `void-event`: faqat v2 `POST attendance/events/{guid}/void` (Admin/Buxgalter; Rahbar 403). Qo'lda qo'shish, v1 telefon voqeasi va v1 bekor qilish 503 da qoladi | ea31def | api-v2 §10, runbook §1.7 (4) |
| `LegacyExporterTests` -wal beqarorligi (faqat test) | a03fe1b | — |

0.3.2 tarkibi — `docs/reliz-0.3.2.md`; ma'lum cheklovlar — `docs/reliz-0.3.1.md`. Mijozga 0.3.3 o'rnatiladi (0.3.2 paketi ishlatilmaydi).
