namespace Oylik.Data.Agent;

/// <summary>
/// agent.json JSON Schema — <c>docs/agent.schema.json</c> bilan AYNAN bir xil (test tekshiradi; ikkalasi scratch skriptdan yasaladi).
/// Agent uni agent.json yoniga <c>agent.schema.json</c> nomi bilan yozadi — muharrirlar (VS Code, AI) sxemani ko'rsin.
/// Ish vaqtidagi tekshiruv — <see cref="AgentConfigParser"/>/<see cref="AgentConfig.Validate"/> (shu qoidalar, kutubxonasiz).
/// </summary>
public static class AgentConfigSchema
{
    public const string Json = """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "https://github.com/avazbekm/oylik/docs/agent.schema.json",
  "title": "Oylik agent sozlamasi (agent.json)",
  "description": "Oylik.Agent yagona sozlama manbai: server manzillari va terminallar ro'yxati. Parollar bu faylda turmaydi (agent.secrets, DPAPI): ochiq yozilsa agent shifrlab saqlaydi va o'rniga \"<saqlangan>\" qo'yadi. Xato faylda agent oxirgi to'g'ri sozlama bilan davom etadi (log va tray: qator + sabab).",
  "type": "object",
  "additionalProperties": false,
  "properties": {
    "$schema": {
      "type": "string"
    },
    "initialLookBackDays": {
      "type": "integer",
      "minimum": 0,
      "maximum": 30,
      "default": 30,
      "description": "Kursori yo'q terminal (yangi terminal yoki agent.db yangidan yaratilgan) uchun terminal tarixidan necha kun orqaga o'qiladi. 0 — faqat hozirdan (eski voqealar olinmaydi)."
    },
    "autoClockFix": {
      "type": "boolean",
      "default": false,
      "description": "Terminal soati agent soatidan 2 daqiqadan ko'p farq qilsa agent o'zi tuzatadi (kuniga bir marta, log). false — faqat ogohlantirish (holatda clockDriftSec)."
    },
    "server": {
      "type": "object",
      "description": "Server manzillari: lokal (asosiy, LAN) va global (zaxira, domen). Ikkalasi bitta serverga tegishli bo'lishi kerak.",
      "additionalProperties": false,
      "properties": {
        "local": {
          "type": [
            "string",
            "null"
          ],
          "description": "http://192.168.1.10:5000 kabi (http/https)",
          "examples": [
            "http://192.168.1.10:5000"
          ]
        },
        "global": {
          "type": [
            "string",
            "null"
          ],
          "description": "https://oylik.example.uz kabi (http/https)",
          "examples": [
            "https://oylik.example.uz"
          ]
        }
      }
    },
    "terminals": {
      "type": "array",
      "description": "Hikvision yuz terminallari (eng ko'pi 10). Hozircha agent faqat birinchi yoqilgan terminal bilan ishlaydi, qolganlari «kutilmoqda».",
      "maxItems": 10,
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": [
          "url"
        ],
        "properties": {
          "serial": {
            "type": "string",
            "description": "Qurilma seriya raqami — terminal kaliti (IP almashsa ham). Bo'sh qoldirilsa agent birinchi ulanishda o'zi yozadi."
          },
          "name": {
            "type": "string",
            "maxLength": 40,
            "description": "Eshik nomi («Asosiy», «Garaj», «Orqa eshik»); agent ichida takrorlanmaydi; bo'sh — «Terminal N»."
          },
          "url": {
            "type": "string",
            "description": "Terminal manzili: 192.168.1.2 yoki http://192.168.1.2 (http/https)",
            "examples": [
              "192.168.1.2"
            ]
          },
          "mode": {
            "type": "string",
            "enum": [
              "button",
              "auto",
              "in",
              "out"
            ],
            "default": "button",
            "description": "button — Tugma bilan (ekranda Kelish/Ketish tugmasi, standart); auto — Avtomatik (so'ramaydi, oxirgi holatga qarab); in — Faqat kirish; out — Faqat chiqish."
          },
          "enabled": {
            "type": "boolean",
            "default": true,
            "description": "O'chiq terminal so'ralmaydi."
          },
          "password": {
            "type": [
              "string",
              "null"
            ],
            "description": "Admin paroli — faqat kiritish uchun: agent o'qib shifrlab saqlaydi va \"<saqlangan>\" qo'yadi."
          }
        }
      }
    }
  },
  "examples": [
    {
      "server": {
        "local": "http://192.168.1.10:5000",
        "global": "https://oylik.example.uz"
      },
      "autoClockFix": false,
      "initialLookBackDays": 30,
      "terminals": [
        {
          "serial": "DS-K1T343MX20230001",
          "name": "Asosiy eshik",
          "url": "192.168.1.2",
          "mode": "button",
          "enabled": true,
          "password": "<saqlangan>"
        },
        {
          "serial": "",
          "name": "Garaj",
          "url": "192.168.1.3",
          "mode": "in",
          "enabled": true
        }
      ]
    }
  ]
}

""";
}
