# Savitar Player

[English](README.md) · [Deutsch](README.de.md) · [Español](README.es.md) ·
[Português (Brasil)](README.pt-BR.md) · [Русский](README.ru.md) · [简体中文](README.zh-CN.md)

**Un reproductor de vídeo para Windows hecho para la imagen.** Gratis, sin cuenta, sin telemetría, sin
ventas encubiertas: todas las funciones abiertas a todo el mundo, en Windows 10 y 11, x64.

Savitar Player hace lo que la mayoría de los reproductores dejan a un segundo programa, a la vez y con
la película en marcha:

- **Movimiento fluido**: fotogramas generados en tiempo real, para que una película de 24 fps se mueva
  con la claridad de una tasa mayor, sin ese aspecto de telenovela.
- **Imagen más nítida y limpia**: escalado, debanding y dithering donde ayudan, a la resolución propia
  de la película en lugar del compromiso que el reproductor elige por ti.
- **HDR que encaja con tu pantalla**: brillo y negro se resuelven desde tu monitor y se calibran con
  rampas de referencia y una lectura en vivo, para que las altas luces caigan donde deben y no donde
  las adivina un ajuste.
- **Audio que encaja con la sala**: ecualizador por altavoz, modo nocturno y sonido envolvente bajado a
  estéreo con un filtro binaural medido.
- **Subtítulos sin buscarlos**: subtítulos automáticos sincronizados con las palabras habladas, y
  traducción a tu idioma cuando la película no trae ninguno legible.
- **Ver juntos**: una sesión compartida por tu propia red: las dos salas ven el mismo fotograma y oyen
  el mismo instante.
- **Exportar**: clips e imágenes escritos directamente desde el reproductor, acelerados por hardware
  cuando tu GPU lo ofrece.

Y te dice la verdad sobre lo que está haciendo: un contador de fotogramas perdidos en vivo con una
sugerencia concreta cuando la imagen sufre, un informe de fallos que lleva tu build y tu log con los
nombres de archivo ya borrados, y ninguna analítica.

![Savitar Player reproduciendo una película con la barra lateral abierta](https://savitar-player.pages.dev/assets/player-main.jpg)

![Modo de recorte en Savitar Player](https://savitar-player.pages.dev/assets/player-trim.jpg)

## Descargar

Este repositorio es la página de descarga del reproductor, no su código fuente: contiene las versiones
y las notas, y el código del reproductor no se publica aquí.

Consigue el instalador o el zip portátil en la **[última versión](../../releases/latest)**. Los dos
aparecen con su tamaño, y su SHA-256 está en `SHA256SUMS.txt` en esa misma versión, así compruebas
exactamente lo que has descargado (`sha256sum -c SHA256SUMS.txt`). Los mismos archivos, las notas de
cada beta y una galería de imágenes están en la web, **<https://savitar-player.pages.dev>**.

[**Discord**](https://discord.gg/g5HzuXYPAs) para ayuda, avisos de versión y charla de cine ·
[**Ko-fi**](https://ko-fi.com/savitarmedia) si quieres dejar una propina, que no compra nada pero se
agradece.

- **Instalador**: no pide contraseña de administrador, instala para el usuario actual y ofrece
  *Install for all users* si prefieres que vaya a Program Files.
- **Zip portátil**: descomprímelo donde quieras y ejecuta `SavitarPlayer.exe`. Nada que instalar.

La descarga aún no está firmada, así que Windows SmartScreen avisará la primera vez. Compara el hash
con el publicado y sabrás exactamente qué tienes.

## Verifica tu descarga

La descarga aún no está firmada con un certificado, así que Windows SmartScreen avisa la primera vez
que la ejecutas. Comprueba el archivo tú mismo antes:

1. Descarga `SHA256SUMS.txt` de la misma versión que el archivo.
2. En PowerShell, ejecuta `Get-FileHash .\SavitarPlayer-<version>-setup.exe -Algorithm SHA256` (para
   el zip, usa el nombre del zip) y compara el resultado con la línea correspondiente en
   `SHA256SUMS.txt`.
3. Si quieres una segunda opinión, sube el archivo a [VirusTotal](https://www.virustotal.com/). Una
   versión nueva sin firmar suele recibir de una a tres advertencias de escáneres que marcan cualquier
   archivo sin firmar; el SHA-256 que coincide es lo que demuestra que tienes el archivo que
   publicamos.

## Qué hay en la carpeta

El zip portátil se descomprime en todo el mundo del reproductor. El `SHA256SUMS.txt` de dentro lleva
el SHA-256 de cada archivo, así que cualquier archivo se puede comprobar por separado.

| Archivo o carpeta | Qué es |
|---|---|
| `SavitarPlayer.exe` | El reproductor. No hay que ejecutar nada más a mano. |
| `mpv\` | El motor de reproducción, con su propio `mpv.com` para ejecución en consola y su configuración. |
| `vapoursynth\` | El entorno de scripts en el que están escritos los filtros de imagen y la generación de fotogramas. |
| `ffmpeg\` | Se usa para exportar clips e imágenes y para leer el audio de un archivo para la forma de onda. |
| `asr\` | El reconocedor de voz de los subtítulos automáticos. |
| `translate\` | El proceso de traducción cuando una película no trae subtítulos legibles. |
| `licenses\`, `NOTICE.txt`, `LICENSE.txt` | Cada componente incluido con su licencia y origen, y las condiciones del reproductor. |
| `packages\` | Se crea cuando el reproductor descarga un paquete de cómputo, un modelo de voz o de traducción. Antes no existe y nunca forma parte del zip. |
| `SHA256SUMS.txt` | El SHA-256 de cada archivo del paquete. |
| `frame-generation.vpy` | Se escribe junto a mpv mientras se reproduce una imagen generada, y se retira después. No se distribuye. |

Los ajustes, el log y los paquetes descargados viven en `%LOCALAPPDATA%\SavitarPlayer\` para cualquier
copia, así el zip portátil y una instalación comparten las mismas preferencias.

## Qué necesita tu PC

- Windows 11, o Windows 10 de 64 bits desde la versión 1607. Solo x64.
- Una GPU compatible con DirectX 11 y un controlador actual.
- 8 GB de RAM.
- Unos 700 MB de espacio libre.

No hace falta nada más: el entorno de ejecución de .NET y el de Visual C++ que usa viajan en la carpeta del reproductor, así que no hay que descargar .NET ni instalar ningún redistribuible.

Las funciones de imagen más pesadas son opcionales y nunca se activan solas: la generación de
fotogramas funciona en cualquier tarjeta Vulkan 1.2, y el paquete de cómputo alternativo para ella lo
descarga el propio reproductor si lo quieres. Los subtítulos automáticos y la traducción son un paquete
aparte, también bajo petición.

## Si algo va mal

- **Windows dice que te ha protegido.** La descarga aún no está firmada. Elige *Más información* →
  *Ejecutar de todos modos*, o usa el zip portátil. Comparar el hash con `SHA256SUMS.txt` informa más
  que el aviso.
- **El instalador rechaza `C:\Program Files`.** Esa carpeta necesita la instalación para todos los
  usuarios. Vuelve a la página de cuenta y elige *Install for all users*; Windows pedirá permiso una
  vez y el reproductor irá a `C:\Program Files\SavitarPlayer`.
- **Un paquete ha ido a `%LOCALAPPDATA%\SavitarPlayer\packages\compute-pack` en vez de junto al
  reproductor.** Es lo correcto y no un descuido: una instalación en Program Files es de solo lectura
  para un usuario estándar, así que el reproductor guarda sus paquetes donde puede escribir. La tarjeta
  Quality nombra la carpeta que encontró.
- **Una película se abre pero no reproduce.** Abre Ajustes → ABOUT y pulsa *Report a bug*: adjunta el
  build, el log y `diagnostics.txt`, con tus nombres de archivo ya borrados. Los mismos archivos están
  en `%LOCALAPPDATA%\SavitarPlayer\` (`app.log`, `diagnostics.txt`, `dumps\` si mpv se cerró solo).
- **Una segunda copia del reproductor.** Dos ventanas pueden abrir películas distintas a la vez; el
  ajuste está en Ajustes → PLAYBACK → *Open multiple instances*.
- **Smooth motion no hace nada.** La generación de fotogramas necesita una tarjeta Vulkan 1.2; el
  contador bajo la imagen dice qué está haciendo la máquina y la tarjeta Quality dice si hay un
  generador en marcha.
- **Ejecutarlo desde dentro del zip.** Descomprímelo primero y ejecútalo desde su propia carpeta: un
  reproductor abierto desde dentro del archivo no puede escribir los archivos que necesita a su lado.
- **Empezar de cero.** Ajustes → RESET → *Reset to defaults & clear data* restaura una instalación nueva y elimina logs, cachés y paquetes descargados; *Delete compute pack* elimina solo el paquete de cómputo. Borrar `%LOCALAPPDATA%\SavitarPlayer\` hace lo mismo a mano; el programa instalado sigue intacto hasta que lo desinstales.

## Soporte

- **Informes de fallos:** [el gestor de informes](../../../savitar-player-reports/issues)
- **Los Issues de este repositorio están cerrados.** Solo contiene versiones; usa el gestor de informes de arriba o el botón del reproductor.
- **El botón Report a bug del propio reproductor** adjunta el build y el log, con tus nombres de
  archivo ya borrados, y nada sobre ti sale del equipo.

## Licencia

Uso libre de todas las funciones; no se vende nada. Las condiciones completas — `LICENSE.txt`, versión
5 — viajan junto a `SavitarPlayer.exe` y se leen en Ajustes → ABOUT.
