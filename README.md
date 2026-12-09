# USB Onarıcı

Bozuk sektörleri olan USB bellek, SD kart, harici veya dahili diskler için küçük bir Windows aracı. İki işi var:

1. **Tara ve Bölüm Aç:** Diski 1 MB'lık bloklar halinde test eder, bozuk yerleri bulur ve **yalnızca en büyük sağlam alana** yeni bir bölüm açıp biçimlendirir. Böylece bozuk alanlar bölümün dışında kalır ve disk yeniden güvenle kullanılabilir.
2. **Veri Kurtar (format atmadan):** Bozuk diske hiçbir şey yazmadan dosyaları başka bir diske kopyalar. Okunamayan kısımları atlar ve neyin kurtarılamadığını raporlar.

![Windows](https://img.shields.io/badge/Windows-10%2F11-0078D6) ![.NET](https://img.shields.io/badge/.NET-10-512BD4) ![Lisans](https://img.shields.io/badge/lisans-MIT-green)

## İndirme

[Releases](../../releases/latest) sayfasından `UsbOnarici-x.y.z.zip` dosyasını indirin, açın ve `UsbOnarici.exe`'yi çalıştırın.

- **.NET 10 Desktop Runtime** gerekir. Kurulu değilse program ilk açılışta indirme bağlantısı gösterir ([buradan da indirilebilir](https://dotnet.microsoft.com/download/dotnet/10.0)).
- Program diske doğrudan eriştiği için **yönetici izni** ister.
- Exe imzalı olmadığı için Windows SmartScreen uyarı verebilir: "Ek bilgi → Yine de çalıştır".

## Kullanım

### 1) Tara ve Bölüm Aç

> ⚠️ Tam test ve bölüm oluşturma, seçilen diskteki **tüm verileri siler.** Önce "Veri Kurtar" sekmesiyle verilerinizi alın.

1. Diski seçin.
2. Test türünü seçin:
   - **Tam test (önerilen):** Her bloğa kendine özgü bir desen yazar, disk tamamen yazıldıktan sonra hepsini geri okuyup karşılaştırır. Kapasitesini olduğundan büyük gösteren **sahte USB'leri** de yakalar.
   - **Hızlı test:** Yalnızca okur, veriye dokunmaz. Okunabilen ama yazılınca bozulan alanları kaçırabilir.
3. **Taramayı Başlat.** Renkli harita sağlam (yeşil) ve bozuk (kırmızı) alanları gösterir.
4. Tarama bitince en büyük kesintisiz sağlam alan mavi ile işaretlenir. Bozuk bölgelerin çevresinde ayarlanabilir bir **güvenlik payı** bırakılır (varsayılan 16 MB), çünkü bozuk alanlar zamanla genişleyebilir.
5. Dosya sistemini (exFAT / NTFS / FAT32) ve etiketi seçip **Sağlam Alana Bölüm Oluştur**'a basın.

### 2) Veri Kurtar (format atmadan)

1. Kaynak (bozuk) sürücüyü ve başka bir diskteki hedef klasörü seçin.
2. **Kurtarmayı Başlat.** Dosyalar `Hedef\Kurtarilan_<harf>\` altına, orijinal klasör yapısıyla kopyalanır.

- Okunamayan 1 MB'lık parçalar 4 KB'lık sektörlerle tekrar denenir, böylece bozuk yerin yanındaki sağlam veri de kurtarılır.
- Kısmen okunabilen dosyalar isteğe bağlı olarak kaydedilir; okunamayan yerler sıfırla doldurulur.
- Bağlantı koparsa (bozuk USB'lerde sık olur) tekrar takıp başlatın: sağlam kopyalanmış dosyalar atlanır, hasarlılar yeniden denenir.
- Hedefteki `_KURTARMA_RAPORU.txt` hasarlı dosyaları, kurtarılamayanları ve okunamayan klasörleri listeler.

**Sınır:** Dosya sistemi açılabiliyor olmalı. Windows sürücüyü "RAW" gösteriyor veya "biçimlendirmeniz gerekiyor" diyorsa bu sekme dosya listesini okuyamaz.

## Güvenlik önlemleri

Aşağıdaki diskler **hiçbir zaman listelenmez:**

- Windows'un açıldığı disk ve sistem (EFI) diski
- Windows sürücüsünü (C:) barındıran disk
- Sayfa dosyasını (`pagefile.sys`) barındıran disk
- Depolama Alanları (Storage Spaces) sanal diskleri

Ayrıca:

- Dahili bir diski silecek her adımda, disk numarasının **elle yazılması** gerekir.
- Bölüm oluşturulmadan hemen önce disk numarasının hâlâ aynı diske ait olduğu (ad ve boyut) yeniden doğrulanır.
- Veri kurtarmada kaynak diske hiçbir şey yazılmaz; hedef aynı fiziksel diskteyse uyarı verilir.

Yine de bu araç disk siler. Doğru diski seçtiğinizden emin olun; sorumluluk kullanıcıya aittir (bkz. [LICENSE](LICENSE)).

## Nasıl çalışır?

- Tarama `\\.\PhysicalDriveN` üzerinden önbelleksiz (`FILE_FLAG_NO_BUFFERING | WRITE_THROUGH`) ham okuma/yazma yapar. Tam testte önce `diskpart clean` ile birimler kaldırılır.
- Bölüm `diskpart` ile `create partition primary offset=… size=…` komutuyla tam olarak sağlam aralığa açılır (2 TB altı MBR, üstü GPT).
- İlk 1 MB bölüm tablosu için ayrılır; bu alan bozuksa disk bu yöntemle kullanılamaz.

## Kaynaktan derleme

[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) ile:

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## Lisans

[MIT](LICENSE)
