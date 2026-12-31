namespace MessageService.Web.Tests.TestSupport;

/// <summary>LINE 官方文件的 webhook 範例，原樣保留；欄位名稱以它為準。
/// 來源：https://developers.line.biz/en/reference/messaging-api/ 的「Unsend event」與「Edit event」，
/// 取得日期 2026-12-30。</summary>
public static class LineWebhookSamples
{
    public const string Unsend = """
        {
          "destination": "xxxxxxxxxx",
          "events": [
            {
              "type": "unsend",
              "mode": "active",
              "timestamp": 1462629479859,
              "source": {
                "type": "group",
                "groupId": "Ca56f94637c...",
                "userId": "U4af4980629..."
              },
              "webhookEventId": "01FZ74A0TDDPYRVKNK77XKC3ZR",
              "deliveryContext": {
                "isRedelivery": false
              },
              "unsend": {
                "messageId": "325708"
              }
            }
          ]
        }
        """;

    public const string MessageEdited = """
        {
          "destination": "xxxxxxxxxx",
          "events": [
            {
              "type": "messageEdited",
              "replyToken": "950e63e8f46542ab89f645b4c2a1180a",
              "message": {
                "type": "text",
                "id": "610830548529053697",
                "quoteToken": "XyiyoB3R1BA...",
                "text": "Edited message"
              },
              "webhookEventId": "01KPW6071XGPXPAF4XCN96XEAN",
              "deliveryContext": {
                "isRedelivery": false
              },
              "timestamp": 1776914799524,
              "source": {
                "type": "group",
                "groupId": "Ca56f94637c...",
                "userId": "U4af4980629..."
              },
              "mode": "active"
            }
          ]
        }
        """;
}
