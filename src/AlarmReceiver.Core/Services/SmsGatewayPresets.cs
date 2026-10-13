using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Vorbelegungen für verbreitete Gegenstellen. Sie füllen nur die Felder eines <see cref="SmsGateway"/> vor; es gibt
/// keine anbieterspezifische Programmlogik. Weitere Anbieter lassen sich ohne Programmänderung einrichten.
/// </summary>
public static class SmsGatewayPresets
{
    public sealed record Preset(string Key, string Title, string Hint, Func<SmsGateway> Create);

    public static readonly IReadOnlyList<Preset> All =
    [
        new("cm", "cm.com Business Messaging",
            "Product Token aus dem cm.com-Kundenportal als Token eintragen, Absenderkennung höchstens 11 Zeichen. " +
            "Erfolg: errorCode 0 in der Antwort.",
            () => new SmsGateway
            {
                Name = "cm.com",
                Method = SmsHttpMethod.Post,
                Url = "https://gw.messaging.cm.com/v1.0/message",
                Headers = "X-CM-PRODUCTTOKEN: {{Token}}",
                BodyFormat = SmsBodyFormat.Json,
                Body = """
                    {
                      "messages": {
                        "msg": [
                          {
                            "from": "{{Absender}}",
                            "to": [ { "number": "{{Nummer}}" } ],
                            "body": { "type": "auto", "content": "{{Text}}" },
                            "minimumNumberOfMessageParts": 1,
                            "maximumNumberOfMessageParts": 8
                          }
                        ]
                      }
                    }
                    """,
                SenderId = "AlarmRcv",
                NumberFormat = SmsNumberFormat.DoubleZero,
                SuccessJsonPath = "errorCode",
                SuccessJsonValue = "0",
            }),
        new("lancom", "LANCOM-Router (Mobilfunk)",
            "Adresse des Routers anpassen, Benutzer und Passwort eines Administrators mit Recht für den SMS-Versand eintragen. " +
            "Der Router versendet höchstens 160 Zeichen je SMS und etwa 10 SMS pro Minute. Bei selbstsigniertem Zertifikat " +
            "den SHA-256-Fingerabdruck hinterlegen. Nach dem Testversand ggf. einen Erfolgstext aus der Antwort eintragen.",
            () => new SmsGateway
            {
                Name = "LANCOM-Router",
                Method = SmsHttpMethod.Get,
                Url = "https://192.168.1.254/sms/?DestinationAddress={{Nummer}}&Content={{Text}}&oldauth",
                BodyFormat = SmsBodyFormat.None,
                BasicAuth = true,
                UserName = "root",
                NumberFormat = SmsNumberFormat.National,
                MaxLength = 160,
                LongText = SmsLongText.Split,
            }),
        new("empty", "Leer (eigener Anbieter)",
            "Adresse, Kopfzeilen und Inhalt nach der API-Beschreibung des Anbieters ausfüllen.",
            () => new SmsGateway
            {
                Name = "Neuer Versandweg",
                Method = SmsHttpMethod.Post,
                Url = "https://",
                BodyFormat = SmsBodyFormat.Json,
                Body = """{ "to": "{{Nummer}}", "text": "{{Text}}" }""",
            }),
    ];
}
