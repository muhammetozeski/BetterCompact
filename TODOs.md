# TODOs

- **Claude Code ve Codex için mesaj içi resim bildirimi ekle**
  - `BetterCompactCore` içindeki ortak sözleşme hazır: `CompactMessage.ImageCount` ve `CompactMessage.ImagePaths`. `MarkdownComposer`, `ImageCount > 0` olduğunda mesajın altına `[N resim atıldı]` ve varsa yalnızca diskte hâlâ bulunan dosyaların yollarını yazar (silinmiş dosyaların yolu yazılmaz).
  - `BetterCompactAntigravity` bu özelliği uyguluyor (`step_type = 14`, `step_payload.f19.f9`).
  - `BetterCompactClaudeCode` (`TranscriptReader.cs`): kullanıcı mesajlarındaki resim içerik bloklarını sayıp varsa ve diskte hâlâ bulunuyorsa dosya yollarını `CompactMessage.ImageCount` ve `CompactMessage.ImagePaths` alanlarına aktar (yalnızca metin içermeyen, sadece resim içeren kullanıcı mesajlarını da koru).
  - `BetterCompactCodex` (`TranscriptReader.cs`): kullanıcı mesajlarındaki `input_image` bloklarını (`attachments` olarak geçmek yerine/görüntüleniyorsa `Çıkarılanlar` altında tekrar listelememek üzere) sayıp varsa ve diskte hâlâ bulunuyorsa dosya yollarını `CompactMessage.ImageCount` ve `CompactMessage.ImagePaths` alanlarına aktar (yalnızca resim içeren kullanıcı mesajlarını da koru).
