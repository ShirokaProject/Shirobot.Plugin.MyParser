# QQ 音乐卡片

在「【网易云音乐】」配置页中开启「【网易云音乐】发送 QQ 音乐卡片」（`send_net_ease_cloud_music_qq_card`，默认开启）并将受信任的 `music-card-sign` 完整接口地址填入「【网易云音乐】音卡签名地址」（`music_card_sign_url`），关闭开关或留空地址均不发送。普通 QQ（`qq`）解析网易云单曲时会并行请求音卡签名；音频准备好后先投递音频，音卡签名成功后随后补发，不阻塞音频。QQ 官方机器人、Telegram 和开发模式跳过签名。原有简介图、语音和文件设置保持生效。

签名接口通过 POST JSON 接收以下结构：

```json
{
  "_platform": {
    "appid": 100495085,
    "appname": "com.netease.cloudmusic",
    "appsign": "da6b069da1e2982db3e386233f68d76d"
  },
  "title": "歌曲标题",
  "singer": "歌手",
  "url": "https://example.invalid/song/123",
  "audio": "https://example.invalid/track.mp3",
  "image": "https://example.invalid/cover.jpg",
  "prompt": "[分享]歌曲标题-歌手"
}
```

`_platform` 中的 `appid`、`appname`、`appsign` 可分别通过「【网易云音乐】音卡自定义 AppId」（`music_card_sign_app_id`，正整数）、「【网易云音乐】音卡自定义 AppName」（`music_card_sign_app_name`）、「【网易云音乐】音卡自定义 AppSign」（`music_card_sign_app_sign`）覆盖；留空时默认使用网易云音乐参数（`100495085`、`com.netease.cloudmusic`、`da6b069da1e2982db3e386233f68d76d`）。

`url` 是歌曲分享页，`audio` 是当前音频资源的播放直链，`image` 取歌曲详情的专辑封面 `al.picUrl`，缺失时传空字符串。音卡使用远程链接，插件不会将本地文件、网易云 Cookie 或下载请求头发给签名服务。请仅分享有权分发的音频。直链过期或受访问限制时，QQ 可能无法播放。

服务自行选择签名账号。响应可以直接是卡片，也可以放在 `data` 或 `data.card` 中，支持对象及 JSON 字符串。插件校验 `view` 为 `music` 且 `meta.music` 为对象后，将完整卡片原文交给 QQ `QOutgoingLightApp`。实际封面、播放地址和签名以服务返回的内容为准。

鉴权名称和值（`music_card_sign_auth_key`、`music_card_sign_auth_value`）同时留空可关闭鉴权。`music_card_sign_auth_location` 支持 `headers`（默认）、`query`、`json`。建议用 HTTPS 和请求头，避免密钥出现在 URL 日志中。音卡请求在后台进行，签名请求超时为 90 秒（需覆盖手表下载音频、上传封面/语音及等待 QQ 签卡回推的时间），不跟随重定向。签名或发送失败时记录日志，不影响音频投递。
