# Mai-Tape — Grabador liviano de clips para Windows

## Objetivo
Aplicación de escritorio para Windows (Windows 10 2004+ como objetivo principal y compatible con Windows 11), ultra liviana, pensada para uso casual con amigos (no streaming). Vive silenciosamente en la bandeja del sistema (System Tray), consume mínimos recursos en segundo plano y responde rápido a atajos globales.

> **Modo de trabajo:** Este repositorio opera en **modo escritura** (creación/edición directa de archivos y ejecución de compilación/pruebas autorizadas).

## Fase actual — Características contempladas
*(Actualizar este bloque al iniciar cada nueva fase para tener a la vista qué abarca el trabajo actual.)*

**Fase 6 completada (`v1.1.0`) — Próxima fase: Fase 7 — Overlay Interactivo y Widget de Grabación (`v1.2.0`):**
- Atajo global para abrir un overlay transparente estilo Xbox Game Bar con acciones clicables y widgets.
- Indicador flotante de grabación en progreso visible únicamente en los modos de grabación de ventana (nunca en pantalla completa).

## Stack técnico elegido
- **Lenguaje / Runtime:** C# sobre **.NET 10** (`net10.0-windows10.0.19041.0` para WinRT APIs en Windows 10 2004+ y compatibilidad con Windows 11).
- **UI:** **WPF** (ventana minimalista de configuración/selector + ícono en System Tray).
- **Captura de video:** **DXGI Desktop Duplication** (`IDXGIOutputDuplication`) para captura de monitores (pantalla completa y Clip instantáneo sin contorno amarillo en Windows 10) + `Windows.Graphics.Capture` (WGC) con Direct3D11 para captura de ventana específica por `HWND` (incluso si queda tapada por otras ventanas) y respaldo de monitor. Las propiedades exclusivas de Windows 11 (como `IsBorderRequired`) se verifican en tiempo de ejecución con `ApiInformation.IsPropertyPresent`.
- **Captura de audio:** WASAPI Loopback (audio del sistema) + opción de micrófono (`NAudio`).
- **Codificación de video:** Aceleración por hardware (GPU: AMD AMF / NVENC / Intel QSV) vía Media Foundation o FFmpeg, con fallback a CPU si no hay GPU compatible.
- **Compresión para Discord:** `ffmpeg.exe` (como sidecar) calculando bitrate objetivo según duración del video.
- **Hooks del sistema (Win32):**
  - `RegisterHotKey` para atajos globales.
  - `SetWinEventHook` (`EVENT_SYSTEM_FOREGROUND`) para detectar cambios de ventana activa sin polling.

## Requisitos funcionales

### Modos de grabación
1. **Clip de los últimos N segundos (Replay Buffer):**
   - Mantener un buffer circular en memoria con paquetes ya codificados (H.264 + AAC) de los últimos `N` segundos (default: 30s).
   - Al presionar el atajo, guardar instantáneamente esos últimos N segundos a un `.mp4` (remux sin recodificar).
   - Permitir activar/desactivar el Replay Buffer desde el tray o desde la ventana principal.
2. **Grabar pantalla completa:**
   - Toggle con atajo global: empieza a grabar el monitor seleccionado y termina al volver a tocar el atajo.
3. **Grabar ventana actual:**
   - Al tocar el atajo, captura la ventana actualmente en foco (`GetForegroundWindow`).
   - Se detiene automáticamente si **cambia la ventana activa** (`EVENT_SYSTEM_FOREGROUND`), si la ventana se cierra, o si se vuelve a presionar el atajo.
4. **Grabar ventana seleccionada:**
   - Permitir al usuario elegir una ventana abierta (lista de ventanas con ícono y proceso).
   - Grabar exclusivamente esa ventana en todo momento (incluso si pierde foco o se tapan partes con otras ventanas) hasta volver a presionar el atajo o hasta que se cierre.

### Parámetros configurables de calidad y audio
- **Video:** FPS (`30`, `60`, `90`, `120`), escala de resolución (`Nativa`, `1080p`, `720p`, `480p`), control de tasa (`VBR`, `CBR`, `Calidad constante`), bitrate objetivo (`kbps`), nivel de calidad (`1–100`), preferencia de encoder (`Automático`, `GPU (Hardware)`, `CPU (Software)`), intervalo de keyframes (`1s–4s`) y captura del cursor.
- **Replay Buffer:** Duración configurable (`10s–180s`) con estimación en vivo de consumo aproximado de RAM.
- **Audio:** Captura independiente de audio del sistema (con volumen) y micrófono (con volumen), más bitrate de audio (`96`, `128`, `192`, `256 kbps`).
- **Discord:** Tamaño objetivo configurable (`10`, `20`, `25`, `50`, `100 MB`), compresión automática opcional y copiado automático al portapapeles.

### Extras
5. **Compresión para Discord:**
   - Comprimir un clip recién grabado (automáticamente o con un botón/acción rápida) para ajustarlo por debajo de un tamaño objetivo configurable (ej. `10 MB`, `20 MB`, `25 MB`).
   - Calcular bitrate de video = `(target_MB * 8192 / duracion_seg) - audio_bitrate` (con margen de seguridad de ~5%) y reducir resolución/FPS automáticamente si el bitrate resulta demasiado bajo.
   - Copiar el archivo resultante al portapapeles de Windows para pegarlo directo en Discord con `Ctrl+V`.

### Dirección visual (UI)
- Estética oscura minimalista inspirada en Antigravity: superficies neutras carbón/pizarra, bordes finos de `1px`, tipografía limpia y jerarquía clara, indicadores de estado discretos (inactivo / armado / grabando) y cero gradientes estridentes o sobrecarga visual.
- App en System Tray con menú contextual oscuro (estado actual, activar/desactivar Replay Buffer, abrir Mai-Tape, abrir carpeta de clips, salir).
- Feedback sutil al grabar / guardar clip (sonido opcional breve o notificación de Windows + cambio de color del ícono en el tray).
- Configuración persistida en `%AppData%\Mai-Tape\config.json` (carpeta de salida, atajos, FPS, calidad/bitrate, duración del replay buffer, límite en MB para Discord, fuentes de audio).

## Arquitectura de módulos
- `Core/Config/` — Modelos de configuración (`AppConfig`, calidad, audio, atajos) y persistencia JSON (`ConfigService`).
- `Core/System/` — `NativeMethods`, `HotkeyManager` (Win32), `ActiveWindowTracker` (`SetWinEventHook`), `WindowEnumerator` (ventanas y monitores), `SoundFeedbackService` (tonos WAV sintetizados) y `StartupManager`.
- `Core/State/` — `RecorderCoordinator`, `IRecorderEngine` / `StubRecorderEngine` (conectado en Fase 2) y `ClipsLibraryService`.
- `Core/Capture/` — Captura DXGI Desktop Duplication para monitores (`DxgiDesktopCapture`), captura WGC por ventana/monitor (`WgcInterop`, `WgcVideoCapture`), abstracción común (`IVideoCaptureSource`) y audio WASAPI (`WasapiAudioCapture`).
- `Core/Encoding/` — Encoder H.264/AAC (GPU/CPU) y muxer `.mp4` (`MediaFoundationMp4Writer`, `MediaFoundationRecorderEngine`), más `ReplayBuffer`, `ReplayFragmentInterceptStream` y `ReplayMp4Remuxer` para el buffer circular en memoria y remux instantáneo.
- `Core/PostProcessing/` — `DiscordCompressor` (wrapper de FFmpeg con cálculo automático de bitrate, reducción de escala/FPS y progreso).
- `UI/` — Tema oscuro minimalista (`UI/Styles/Theme.xaml`), `TrayService`, `HotkeyBox`, `MainViewModel` y ventana principal (`MainWindow`).

## Plan incremental
- [x] **Fase 1 (Base, Win32, Configuración y UI):**
  - [x] Configurar `.csproj` para WinRT (`net10.0-windows10.0.19041.0`), `AppConfig`/`ConfigService`, `HotkeyManager`, `WindowEnumerator`, `ActiveWindowTracker`, `TrayService` y UI minimalista completa.
- [x] **Fase 2 (Captura y grabación simple):** Implementar captura WGC (pantalla + ventana específica) + audio WASAPI + grabación directa a `.mp4` (Modos 2, 3 y 4).
- [x] **Fase 3 (Replay Buffer):** Implementar buffer circular en RAM de N segundos con guardado instantáneo a `.mp4` (Modo 1).
- [x] **Fase 4 (Compresión Discord):** Integrar `DiscordCompressor` con FFmpeg + copiado directo al portapapeles.
- [x] **Fase 5 (Pulido, Empaquetado y Release v1.0.0):** Manejo avanzado de errores (ventana minimizada/restaurada/cerrada, cambios de resolución/monitor, desconexión/reconexión WASAPI en caliente), validaciones finas, optimización de recursos COM/D3D11/MF, instalador Inno Setup con opción para instalar FFmpeg, auto-updater contra GitHub Releases y publicación `v1.0.0` bajo GNU GPLv3.
- [x] **Fase 6 (Personalización, Acciones Rápidas y Compresión Inteligente — v1.1.0):** Ícono sin borde gris, perfiles de sonido de notificación con vista previa, tope de duración configurable para la compresión automática de Discord y acciones rápidas (*Discord*, *Copiar*, *Ubicación*) en el aviso flotante.
- [ ] **Fase 7 (Overlay Interactivo y Widget de Grabación — v1.2.0):** Atajo global para abrir un overlay transparente estilo Xbox Game Bar con acciones clicables y widgets, más un indicador flotante de grabación en progreso visible únicamente en los modos de grabación de ventana (nunca en pantalla completa).

## Estado actual y contexto para la próxima fase (Handoff)

### Qué está completo y aprobado en Fases 1–4
- **Entorno verificado:** Windows 10 22H2 (`10.0.19045.0`) como objetivo principal + compatibilidad Windows 11, `.NET 10` (`net10.0-windows10.0.19041.0`), GPU detectada **AMD Radeon RX 6600** (soporta AMD AMF / Media Foundation H.264 por hardware; fallback automático a CPU verificado).
- **Paquetes NuGet y compilación:** `Vortice.Direct3D11` (`3.8.3`), `Vortice.MediaFoundation` (`3.8.3`), `NAudio.Wasapi` (`3.3.0`) y `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` en `Mai-Tape.csproj`.
- **Base funcional (Fase 1):** `AppConfig` + `ConfigService` (`%AppData%\Mai-Tape\config.json`), instancia única (`Mutex`), System Tray (`TrayService`), `HotkeyManager`, `ActiveWindowTracker` (`EVENT_SYSTEM_FOREGROUND` sin `WM_GETICON` entre procesos), `WindowEnumerator`, `ClipsLibraryService` y `RecorderCoordinator`.
- **Motor real de captura y grabación `.mp4` (Fase 2):**
  - `Core/Capture/DxgiDesktopCapture.cs`, `Core/Capture/IVideoCaptureSource.cs`, `Core/Capture/WgcInterop.cs` y `Core/Capture/WgcVideoCapture.cs`: captura de monitores (`HMONITOR`) con **DXGI Desktop Duplication** (sin contorno amarillo en Windows 10, composición de cursor hardware/monocromo/color en GPU/staging y recuperación ante `AccessLost`, con respaldo automático a WGC para HDR o modos especiales) y captura de ventanas (`HWND`) con `Windows.Graphics.Capture`. Ambos exponen `IVideoCaptureSource` desde el hilo dedicado de video (propiedad única sobre `ID3D11DeviceContext`), tamaño par normalizado y validación en tiempo de ejecución con `ApiInformation.IsPropertyPresent` para `IsCursorCaptureEnabled` e `IsBorderRequired`. En captura de ventanas en Windows 10, `dwm.exe` sigue dibujando el contorno amarillo propio de WGC (en ventanas con `WindowChrome` y `GlassFrameThickness="0"` puede verse desplazado unos píxeles hacia adentro en el borde derecho aunque el área capturada por `item.Size` sea completa).
  - `Core/Capture/WasapiAudioCapture.cs`: captura WASAPI Loopback (sonido de la PC) + micrófono (`NAudio.Wasapi`), downmix estéreo, resampling a 48 kHz, manejo de silencio/deriva y mezcla PCM de 16 bits con volumen independiente (errores de dispositivo no fatales reportados como advertencia).
  - `Core/Encoding/MediaFoundationMp4Writer.cs` y `Core/Encoding/MediaFoundationRecorderEngine.cs`: escritura real a `.mp4` (H.264 + AAC) mediante `Vortice.MediaFoundation` (`IMFSinkWriter`) con aceleración por hardware (`IMFDXGIDeviceManager` + `MFCreateDXGISurfaceBuffer`) y fallback automático a CPU (`Staging` + `MFCreateMemoryBuffer`), soporte de `ResolutionScale`, `RateControlMode` (`ICodecAPI`), intervalo de keyframes y mapeo seguro de bitrate AAC (96/128/160/192 kbps).
  - Conectado en `App.xaml.cs`, `IRecorderEngine` (`RecordingUnexpectedlyStopped`), `RecorderCoordinator` y `MainViewModel` (refresco automático de clips al finalizar).
- **Inicio silencioso y sonido sin filtración:** Al iniciar la app con el clip instantáneo activado, se arma en silencio sin mostrar avisos ni reproducir sonido. Al iniciar una grabación manual (pantalla/ventana), `RecorderCoordinator` lanza `SoundFeedbackService.PlayAsync(SoundCue.StartRecording, drainDelayMs: 80)` en paralelo con la inicialización de D3D11/WGC/Media Foundation (`waitBeforeAudioStart`) y `MediaFoundationRecorderEngine` espera lo que reste justo antes de abrir `WasapiAudioCapture.Start()`, evitando que el tono quede dentro del `.mp4` sin agregar latencia perceptible.
- **Avisos flotantes y reutilización de Explorador:** `OverlayToastWindow` + `OverlayToastService` muestran una tarjeta minimalista (`WS_EX_NOACTIVATE` + `WDA_EXCLUDEFROMCAPTURE`) al guardar, detener o ante errores. Al hacer clic en el aviso o abrir clips/carpetas (`ClipsLibraryService.OpenFolder` / `RevealInExplorer`), se inspeccionan las ventanas de `explorer.exe` vía `Shell.Application`: si la carpeta destino ya está abierta, se restaura/enfoca esa misma ventana y se selecciona el archivo (`SelectItem`) sin abrir una ventana duplicada (con fallback a `SHOpenFolderAndSelectItems` / `explorer.exe /select`).

- **Clip instantáneo / Replay Buffer en RAM (Fase 3):**
  - `Core/Encoding/ReplayBuffer.cs`: buffer circular thread-safe en memoria de fragmentos H.264 + AAC de los últimos `N` segundos (`ReplayBufferSettings.DurationSeconds`, 10–180 s) con colchón de recorte, tope de seguridad, actualización de duración en vivo (`UpdateMaxDurationSeconds`), espera asíncrona al siguiente fragmento (`WaitForNextFragmentAsync`) y captura de snapshot (`TakeSnapshot`).
  - `Core/Encoding/ReplayFragmentInterceptStream.cs`: `Stream` con ventana deslizante en memoria para respaldar `MFByteStream` en formato fMP4 (`TranscodeContainerTypeGuids.Fmpeg4` / `MFCreateFMPEG4MediaSink` como respaldo), capturando el segmento de inicialización (`ftyp` + `moov`) y cada fragmento (`moof` + `mdat`) con duración exacta desde `tfhd`/`trun`/`mdhd` y su desplazamiento original en el flujo (`StreamOffset`), evitando escribir en disco mientras está armado.
  - `Core/Encoding/ReplayMp4Remuxer.cs`: remux rápido sin recodificar desde RAM hacia `.mp4` estándar mediante `CompositeReadOnlyStream` + `IMFSourceReader` + `IMFSinkWriter`, reubicando `tfhd.base_data_offset` de los fragmentos recortados, iniciando desde el keyframe (`CleanPoint`) correspondiente a la ventana de `N` segundos y rebasando `SampleTime` y `DecodeTimestamp` a `00:00`.
  - `Core/Encoding/MediaFoundationMp4Writer.cs` y `Core/Encoding/MediaFoundationRecorderEngine.cs`: soporte de `IMFByteStream` fMP4, forzado de keyframe al guardar (`CODECAPI_AVEncVideoForceKeyFrame`), pausa automática del Replay Buffer al iniciar una grabación directa (restauración/reanudación automática al detener), respaldo automático GPU → CPU también en Replay Buffer y notificación de detenciones inesperadas (`ReplayBufferUnexpectedlyStopped`).
  - Conectado en `IRecorderEngine`, `RecorderCoordinator` (`ClipSaved`, `UpdateReplayBufferDuration`, `RefreshReplayBufferIfArmedAsync`, `ReplayBufferUnexpectedlyStopped`, `SetHotkeyCaptureActive`) y `MainViewModel` (recarga automática en caliente al cambiar monitor/video/audio, refresco automático de la lista de clips y `ResetHotkeysCommand`).
- **Configuración de atajos globales (`UI/Controls/HotkeyBox.xaml(.cs)` y `Core/System/HotkeyManager.cs`):** captura en nivel de ventana (`PreviewKeyDown`/`PreviewKeyUp`/`PreviewMouseDown`) con suspensión automática de `RegisterHotKey` durante la edición para evitar disparos accidentales, visualización en vivo de modificadores, detección de atajos repetidos dentro de Mai-Tape y restauración de predeterminados.
- **Compresión para Discord (`Core/PostProcessing/DiscordCompressor.cs`, `ClipItem`, `ClipsLibraryService`, `MainViewModel` y `MainWindow`):**
  - Detección automática de `ffmpeg.exe` (ruta configurada, carpeta de la app, `%AppData%\Mai-Tape`, `PATH` y ubicaciones comunes de Windows), búsqueda rápida acotada en el primer inicio (`InitialFfmpegSearchCompleted`) con ranking de compilaciones H.264 (`libx264` + `ffprobe` priorizados sobre binarios embebidos) y botones **Buscar** / **Seleccionar...** en *Calidad y Audio → Enviar por Discord*.
  - Lectura de metadatos con `ffprobe.exe` o fallback por `ffmpeg -i` y selección de backend H.264 disponible (`libx264` en 2 pasadas, `h264_mf` o `libopenh264` en 1 pasada), con verificación de peso final y reintento correctivo si excede el objetivo (`10`, `20`, `25`, `50`, `100 MB`).
  - Cálculo automático de bitrate con margen de seguridad del 5% y reducción automática de resolución/FPS cuando el presupuesto es bajo, reporte de progreso en vivo y cancelación en la pestaña *Clips*, compresión automática opcional (`AutoCompress`) al guardar/detener clips y copiado directo del archivo al portapapeles (`CopyToClipboard` vía `Clipboard.SetFileDropList`) para pegar con `Ctrl+V`.
- **Robustez de Clip instantáneo (post-Fase 4):**
  - Detección real de keyframes H.264 por inspección de unidades NAL IDR (AVCC/Annex-B) en `ReplayMp4Remuxer` junto con alineación exacta de `PTS`/`DTS` y escritura explícita de `CleanPoint` para evitar el primer segundo congelado en clips remuxeados.
  - Recuperación automática ante arranque temprano con Windows (monitor temporal `<= 800×600` o audio WASAPI aún no disponible), cambios de pantalla/resolución (`SystemEvents.DisplaySettingsChanged`), desbloqueo de sesión (`SessionUnlock`) y reanudación tras suspensión (`PowerModeChanged`), además de detección de cambio de resolución o falta de cuadros en `DxgiDesktopCapture` y `WgcVideoCapture`.
- **Pulido y empaquetado (Fase 5):**
  - `IVideoCaptureSource` (`CaptureClosedEventArgs`), `DxgiDesktopCapture` y `WgcVideoCapture`: detección de `DeviceRemoved`/`DeviceReset`, cierre/cambio de resolución con motivos claros en español neutro, protección de liberación COM en enumeración de adaptadores/salidas, preservación del último frame válido al minimizar una ventana específica (reanudación automática al restaurar) y centrado de frames redimensionados.
  - `WasapiAudioCapture`: suscripción a `IMMNotificationClient` + worker asíncrono con debounce para reconexión y cambio de dispositivo de audio predeterminado en caliente (sin bloquear callbacks COM ni interrumpir grabaciones).
  - `ActiveWindowTracker`, `MediaFoundationMp4Writer`, `ReplayFragmentInterceptStream`, `MediaFoundationRecorderEngine` y `RecorderCoordinator`: detección de minimizado/restaurado (detención en *Ventana actual*, aviso discreto en *Ventana elegida*), preservación de archivos `.mp4` válidos ante detenciones inesperadas (`WasInterrupted`), validación de carpeta de salida y espacio libre en disco (`150 MB` grabación / `100 MB` clip instantáneo), prevención de colisiones de nombre en el mismo segundo, `IsReplayHealthyForMonitor` para evitar reiniciar el búfer si no cambió el monitor, bloqueo seguro en `Dispose()` y encogimiento automático de la ventana deslizante de fMP4.
  - `CrashLogger` (`%AppData%\Mai-Tape\logs\error.log`), sanitización estricta de enums/rutas/atajos en `ConfigService`, `StartupManager.SyncIfEnabled`, captura global de excepciones en `App.xaml.cs`, caché de ícono en `TrayService` y pinceles congelados en `OverlayToastWindow`.
  - Instalador de FFmpeg integrado (`Core/PostProcessing/FfmpegInstaller.cs` + UI en *Calidad y Audio → Enviar por Discord*) que descarga `ffmpeg-release-essentials.zip`, extrae `ffmpeg.exe`/`ffprobe.exe` a `%LocalAppData%\Programs\FFmpeg\bin`, actualiza el `PATH` del usuario y difunde `WM_SETTINGCHANGE`, además de lectura de respaldo de `PATH` de usuario/sistema en `DiscordCompressor`.
  - Metadatos `1.0.0`, ícono multi-resolución (`Assets/MaiTape.ico`, incrustado como `ApplicationIcon` y recurso WPF en `MainWindow`), `app.manifest` (`asInvoker`, `longPathAware`), `ApplicationHighDpiMode=PerMonitorV2` en `Mai-Tape.csproj` y scripts de empaquetado/instalación (`scripts/publish.ps1`, `installer/Install-MaiTape.ps1`, `installer/Instalar-MaiTape.cmd`, `installer/Uninstall-MaiTape.ps1`, `installer/install-ffmpeg.ps1`, `installer/Mai-Tape.iss`).
  - Correcciones post-prueba Fase 5: recorte de márgenes invisibles de borde/sombra DWM en captura de ventana WGC (`DWMWA_EXTENDED_FRAME_BOUNDS` vs `GetWindowRect` en `WgcVideoCapture`) para eliminar franjas negras derecha/inferior en Windows 10; pop-up minimalista selector de ventana al presionar el atajo de *Ventana específica* (`UI/WindowPickerWindow.xaml(.cs)`, búsqueda en vivo, teclado y exclusión de captura); y supresión de sonidos de notificación y avisos flotantes mientras hay una grabación activa (`OverlayToastService.CloseCurrentImmediate`, `RecorderCoordinator.RecordingStarting` y guardias en `App.xaml.cs` / `MainViewModel.cs`).
  - Auto-updater y release `1.0.0`: `Core/System/UpdateService.cs` (consulta `https://api.github.com/repos/maicet-org/Mai-Tape/releases/latest`, descarga con progreso, validación PE `MZ` + `SHA256SUMS.txt`, lanzamiento desacoplado con `/VERYSILENT /RELAUNCH=1` o asistente interactivo), aviso discreto en barra lateral y tarjeta *Actualizaciones* en *Atajos y General* (`CheckForUpdatesOnStartup`), parametrización y relanzamiento en `installer/Mai-Tape.iss`, `SHA256SUMS.txt` en `scripts/publish.ps1`, workflow `.github/workflows/release.yml`, `.gitignore`, licencia **GNU GPLv3** (`LICENSE`) y `README.md`.

- **Personalización, acciones rápidas y compresión inteligente (Fase 6 — v1.1.0):**
  - `Assets/MaiTape.ico` (16/32/48/256 px PNG-backed) y `UI/Services/TrayService.cs` (`SwapIcon`): ícono limpio sin borde gris claro, con fondo redondeado `#161A21`, carretes `#E6E9F0` y punto superior derecho `#3ECF8E` (dinámico por estado en el tray).
  - `Core/Config/AppConfig.cs`, `Core/Config/ConfigService.cs` y `Core/System/SoundFeedbackService.cs`: enum `SoundPack` (`Classic`, `Soft`, `Minimal`, `Crystal`) sintetizado bajo demanda con caché thread-safe, persistido en `NotificationSoundPack`, propagado a `TrayService`, `App`, `RecorderCoordinator` y `MainViewModel`, con selector y botón **Probar** en *Atajos y General*.
  - `Core/Config/AppConfig.cs` (`DiscordSettings.AutoCompressMaxDurationSeconds`, default `120` s; `TargetSizeMb`, default `20.0`), `ConfigService.Normalize` (presets de duración `0, 30, 60, 120, 180, 300, 600` y tamaño `5–1024 MB`), `Core/State/RecorderCoordinator.cs` (`ClipSavedEventArgs` con `FilePath` y `DurationSeconds`) y `UI/ViewModels/MainViewModel.cs` (`TryAutoCompressClipAsync`, con fallback a `DiscordCompressor.ProbeAsync` si falta la duración): omite la compresión automática cuando el clip supera el límite configurado e informa con banner discreto.
  - Compresión generalizada a **Comprimir** en UI, mensajes, instaladores y `README.md` (manteniendo la clave JSON `discord` para compatibilidad con `config.json` previos), y selector de tamaño objetivo con el logo de Discord junto a los topes oficiales actuales (**20 MB** Gratis, **50 MB** Nitro Basic, **1 GB** Nitro). Sufijo de salida actualizado a `_comprimido_{size}`.
  - `UI/Services/OverlayToastService.cs` (`OverlayToastIcon` + `OverlayToastAction`), `UI/OverlayToastWindow.xaml(.cs)`, `App.xaml.cs` y `MainViewModel.cs`: botones compactos solo de ícono (**Comprimir**, **Copiar**, **Abrir ubicación**) dentro del aviso flotante (`Width="320"`) manteniendo `WS_EX_NOACTIVATE` + `WDA_EXCLUDEFROMCAPTURE`, autocierre extendido (`5.5` s), pausa al pasar el puntero, confirmación visual con check verde sin cerrar el aviso, y bloqueo visual/funcional del ícono **Comprimir** (`Tag="Blocked"`, tooltip rápido, aviso inline `BlockedNoticeText` al hacer clic y sincronización vía `_pendingAutoCompressPath` / `UpdateActionBlockedState`) cuando hay una compresión automática o manual en curso.
  - Versión subida a `1.1.0` en `Mai-Tape.csproj`, `app.manifest`, `MainViewModel.AppVersionText`, `scripts/publish.ps1`, `installer/Mai-Tape.iss`, `installer/Install-MaiTape.ps1` y `.github/workflows/release.yml`.

### Convenciones de UI/UX a respetar en próximas fases
- **Estética:** Oscura minimalista inspirada en Antigravity (`UI/Styles/Theme.xaml`), sin barras verticales de color en los botones de navegación, sin gradientes ni efectos llamativos.
- **Idioma (Español neutro):** Todos los textos visibles al usuario y notificaciones deben estar en **español neutro** (evitar voseo como *"presiona/selecciona/ajusta/aquí"*, nunca *"presioná/elegí/acá"*).
- **Lenguaje natural:** Evitar jerga técnica innecesaria en la UI (usar *"Clip instantáneo"*, *"Modo de calidad"*, *"Procesamiento de video"*, *"Tarjeta gráfica"*, *"Sonido de la PC"*, *"Comprimir"* en lugar de *"Replay Buffer"*, *"VBR/CBR/CQP"*, *"Keyframes"*, *"Loopback"*, *"Enviar por Discord"*). En el selector de tamaño objetivo de compresión, mostrar el logo de Discord únicamente junto a los topes oficiales (**20 MB** Gratis, **50 MB** Nitro Basic, **1 GB** Nitro). El intervalo de keyframes (`KeyframeIntervalSeconds = 2` por defecto) permanece interno en `config.json` sin exponerse en la UI. Los datos numéricos comprensibles (`FPS`, `Mbps`, `MB en RAM`, duración) sí se muestran.
- **Ícono de la aplicación:** Evitar bordes o contornos grises claros alrededor del ícono principal para mantener armonía visual en la barra de tareas de Windows.
- **Indicador de grabación en vivo (Fase 7):** Debe mostrarse **exclusivamente** al grabar una ventana (`RecordingActiveWindow` o `RecordingSelectedWindow`) y ocultarse siempre en `RecordingFullscreen` para no aparecer dentro del video grabado.
- **Capturas externas (Lightshot / Print Screen):** `ActiveWindowTracker` no consulta íconos entre procesos y `MainWindow` usa `WM_GETMINMAXINFO` + `GlassFrameThickness="0"`. Si Windows tiene activado *"Usar el botón Imprimir pantalla para abrir el recorte de pantalla"* o el IDE lanza el proceso elevado, eso puede interferir con el atajo de Lightshot mientras la ventana está enfocada.
- **Notas de lanzamiento (`RELEASE_NOTES.md`):** Antes de cerrar cada nueva fase/versión, redactar las notas curadas en `RELEASE_NOTES.md` (en español neutro), ya que `.github/workflows/release.yml` las lee automáticamente mediante `body_path: RELEASE_NOTES.md` (`generate_release_notes: false`) y valida que el archivo exista y no esté vacío.

### Punto exacto de integración — Fase 7 (`v1.2.0`)
- **Overlay interactivo transparente estilo Xbox Game Bar:**
  - `Core/Config/AppConfig.cs` y `Core/System/HotkeyManager.cs`: añadir `HotkeyAction.ToggleOverlay` (ej. `Alt + G` o combinación configurable sin conflicto con los atajos existentes y con soporte en `HotkeyBox`).
  - Nueva ventana `UI/OverlayHubWindow.xaml(.cs)`: ventana a pantalla completa/monitor actual semitransparente oscura minimalista (`AllowsTransparency="True"`, `Topmost="True"`, `WDA_EXCLUDEFROMCAPTURE`, cierre con `Esc` o volviendo a presionar el atajo) con paneles/widgets clicables:
    - Controles rápidos de captura (**Guardar clip instantáneo**, **Grabar pantalla**, **Grabar ventana actual**, **Elegir ventana** / abrir `WindowPickerWindow`, **Detener grabación**).
    - Estado rápido del **Clip instantáneo** (toggle armado/desarmado) y **Audio** (silenciar/volumen rápido de *Sonido de la PC* y *Micrófono*).
    - Lista compacta de **Clips recientes** con acciones rápidas (*Abrir*, *Copiar*, *Comprimir*, *Carpeta*).
  - Conectado en `App.xaml.cs`, `RecorderCoordinator.cs` (`OverlayToggleRequested`) y `MainViewModel.cs`.
- **Indicador flotante de grabación en progreso (estilo Game Bar):**
  - Nueva ventana `UI/RecordingIndicatorWindow.xaml(.cs)`: píldora/ícono discreto `Topmost="True"`, `WS_EX_NOACTIVATE` + `WS_EX_TOOLWINDOW`, mostrando punto rojo, tiempo transcurrido y acceso rápido opcional para detener/abrir el overlay.
  - **Regla estricta de visibilidad:** mostrarlo **únicamente** cuando `RecorderMode` sea `RecordingActiveWindow` o `RecordingSelectedWindow`; **nunca** mostrarlo en `RecordingFullscreen` (para evitar que aparezca en el video final). Evaluar además su posición para no solapar innecesariamente la ventana grabada si el usuario elige esquina o posición fija.
