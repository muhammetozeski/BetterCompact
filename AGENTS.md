# BetterCompact Proje Hafızası

## Kurulum Konumları ve Hardlink Kuralı

Bu çözüm 3 tek-dosya (self-contained `win-x64`) CLI aracı üretir:
- `BetterCompactAntigravity.exe`
- `BetterCompactClaudeCode.exe`
- `BetterCompactCodex.exe`

Her araç iki konumda bulunur ve **ikisi de `C:` sürücüsündedir**:
1. Programlar konumu (asıl dosya): `C:\E\kp\aaBenimProgramlarim\BetterCompact<Araç>\BetterCompact<Araç>.exe`
2. Skill konumu (NTFS hardlink): `C:\Users\Portakal\.agents\skills\BetterCompact\bin\BetterCompact<Araç>.exe`
   *(Not: `C:\Users\Portakal\.claude\skills\BetterCompact` ve `C:\Users\Portakal\.gemini\config\skills\BetterCompact` zaten bu klasöre junction/symlink ile bağlıdır.)*

### Zorunlu Hardlink Kuralı
- İki konuma **ASLA ayrı kopya koyma** — diskte 1 kere yer kaplaması için her zaman **NTFS hardlink** kullan.
- Yeni sürüm yayınlarken:
  1. `NewTemp` ile aldığın geçici klasöre `dotnet publish -c Release -r win-x64 --self-contained true` çalıştır.
  2. Üretilen `.exe` dosyasını `C:\E\kp\aaBenimProgramlarim\BetterCompact<Araç>\BetterCompact<Araç>.exe` üzerine yaz.
  3. Eğer skill `bin\` altındaki dosya zaten aynı NTFS kaydına hardlink'liyse (`fsutil hardlink list` ile doğrula), asıl dosyanın üzerine yazmak ikisini birden otomatik günceller; bağlantı kopmuşsa veya ayrı kopyaysa skill `bin\` içindeki eski kopyayı silme kurallarına uyarak (`NewTemp` ile taşıyıp) yerine `New-Item -ItemType HardLink` ile yeni hardlink oluştur.
  4. `fsutil hardlink list "C:\Users\Portakal\.agents\skills\BetterCompact\bin\BetterCompact<Araç>.exe"` çıktısında her iki yolun da listelendiğini kanıtla.

---

## ZORUNLU TESLİM KURALI: COMMİT + PUSH + YAYINLAMA (İSTİSNASIZ!)

Bu projede kod değişikliği yapıp işi yarım bırakmak, derlemeden / yayınlamadan / commit ve push atmadan kullanıcıya dönmek **KESİNLİKLE YASAKTIR**. Bu adımları kullanıcıya bırakma, kullanıcının tekrar hatırlatmasını bekleme.

Her anlamlı kod veya dokümantasyon değişikliğinden sonra şu adımların **TAMAMINI** eksiksiz yapmadan görevi bitmiş sayma:

1. **Derle ve Doğrula:** Tüm çözümü (`BetterCompact.slnx`) `Release` modunda **0 uyarı, 0 hata** ile derle.
2. **Yayınla ve Kur (Hardlink ile):**
   - Etkilenen tüm araçları (`BetterCompactCore` değiştiyse 3 aracın tamamını!) `win-x64 --self-contained true` olarak yayınla.
   - `C:\E\kp\aaBenimProgramlarim\BetterCompact*\` ve `C:\Users\Portakal\.agents\skills\BetterCompact\bin\` konumlarını **hardlink** bütünlüğünü koruyarak güncelle.
   - Değişen bayrak veya davranış varsa `README.md` ve `C:\Users\Portakal\.agents\skills\BetterCompact\SKILL.md` dosyalarını da güncelle.
3. **Gerçek Çalıştırma Testi Yap:** Yayınlanan `.exe` dosyalarını gerçek sohbet verileriyle bizzat çalıştırıp çıktıyı doğrula.
4. **Düzgün Git Commit At:**
   - Senden önce repoda kalmış ilgisiz commit'lenmemiş değişiklikler varsa onları **ayrı commit** olarak ayır; kendi değişikliklerini kendi temiz, açıklayıcı commit mesajınla commit'le.
   - `git status` içinde unutulmuş dosya veya kirli çalışma ağacı bırakma.
5. **Uzak Repoya Push Yap:**
   - `git push origin main` komutunu çalıştırıp değişikliklerin GitHub'a geçtiğini doğrula. (Ağ/yetki hatası oluşursa sessizce geçme, hatayı açıkça raporla.)
