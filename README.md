<p align="center">
  <img src="src/BarracudaX/Assets/headphones-master.png" width="64" alt="">
</p>

<h1 align="center">Barracuda X Control</h1>
<p align="center">Kulaklığının ayarları, tek bir küçük pencerede.</p>

<p align="center"><a href="https://github.com/yunusornek/barracuda-x-control/releases/latest/download/BarracudaX.exe"><strong>Windows için indir ↓</strong></a></p>

<table align="center"><tr>
  <td valign="top"><img src="docs/images/main.png" width="320" alt="Ana ekran"></td>
  <td valign="top"><img src="docs/images/equalizer.png" width="320" alt="Özel ekolayzır"></td>
</tr></table>

- Canlı 10 bant EQ, beş hazır eğri ve saklanan kişisel ayarın.
- Fare tekerleğiyle bant kontrolü; anında dinle, beğenirsen kaydet.
- Pil, bağlantı takibi, otomatik kapanma ve rahatsız etmeyin.
- Türkçe arayüz ve sistem tepsisi desteği.

**Uyumluluk:** Windows 10/11 x64 · Barracuda X (2022) · USB alıcısı `1532:0552`.

`BarracudaX.exe` dosyasını indirip aç. Kurulum gerekmez.

<details>
<summary>Kaynak koddan çalıştır</summary>

Windows ve .NET 10 SDK gerekir.

```powershell
dotnet run --project src/BarracudaX
dotnet run --project tests/BarracudaX.Checks -c Release
```

Paket oluşturmak için: `./scripts/build-release.ps1`

</details>
