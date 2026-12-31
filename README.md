# Mai-Tape

Grabador liviano de clips para Windows, pensado para guardar momentos rápidos y compartirlos fácilmente con amigos. Vive silenciosamente en la bandeja del sistema, usa aceleración por hardware para consumir mínimos recursos y responde al instante con atajos globales.

## Características principales

- **Clip instantáneo (en memoria):** mantiene los últimos `10–180` segundos en RAM y los guarda al instante en `.mp4` sin recodificar ni escribir en disco mientras esperas.
- **Tres modos de grabación directa:**
  - **Pantalla completa:** captura el monitor seleccionado con DXGI Desktop Duplication (sin contorno amarillo en Windows 10).
  - **Ventana actual:** graba la ventana en foco y se detiene automáticamente si cambias de ventana, la minimizas o la cierras.
  - **Ventana específica:** al presionar el atajo se abre un selector rápido (con buscador en vivo y navegación por teclado) para elegir qué ventana capturar, incluso si queda tapada por otras.
- **Audio del sistema y micrófono:** captura independiente con control de volumen (WASAPI) y reconexión automática si cambias o desconectas auriculares/micrófono.
- **Compresión de clips:** reduce el peso de cualquier video por debajo del tamaño objetivo elegido (`10`, `20`, `25`, `50`, `100 MB` o `1 GB`) usando FFmpeg, con compresión automática opcional, límite máximo de duración y copiado automático al portapapeles para pegarlo directo con `Ctrl+V`.
- **Actualizaciones integradas:** comprueba nuevas versiones desde GitHub Releases y se actualiza desde dentro de la aplicación conservando tu configuración y clips.
- **Overlay interactivo con widgets movibles:** presiona `Alt + G` para abrir una barra superior compacta con toggles (**Captura**, **Audio** y **Clips**) y widgets independientes en las esquinas (excluidos de la captura), que puedes mostrar, ocultar y arrastrar libremente con persistencia automática de su posición.
- **Indicador flotante al grabar ventana:** píldora discreta arrastrable con punto rojo, tiempo transcurrido y botones rápidos (*Abrir overlay* y *Detener*) visible únicamente al grabar una ventana, nunca en pantalla completa. Muestra el nombre de la ventana solo al grabar una ventana específica (`Alt + F7`).
- **Interfaz discreta y personalizable:** tema oscuro minimalista, estilos de sonido de notificación con vista previa, avisos flotantes excluidos de la captura con botones rápidos de ícono (*Comprimir*, *Copiar* y *Abrir ubicación*), y silenciado automático mientras hay una grabación en curso.

## Atajos predeterminados

Todos los atajos se pueden personalizar desde **Atajos y General**.

| Acción | Atajo predeterminado |
| --- | --- |
| Guardar clip instantáneo | `Alt + F10` |
| Grabar / detener pantalla completa | `Alt + F9` |
| Grabar / detener ventana actual | `Alt + F8` |
| Elegir y grabar ventana específica | `Alt + F7` |
| Abrir / cerrar overlay interactivo | `Alt + G` |

## Instalación

1. Ve a la sección de **[Releases](https://github.com/maicet-org/Mai-Tape/releases)**.
2. Descarga **`Mai-Tape-Setup-X.Y.Z.exe`** (versión autocontenida: **no** necesitas instalar .NET 10).
3. Ejecuta el instalador (se instala por usuario, sin pedir permisos de administrador).
   - Si tu equipo no tiene **FFmpeg**, el instalador te ofrecerá instalarlo y agregarlo al `PATH` del usuario para habilitar la compresión de clips.
   - También puedes instalar FFmpeg en cualquier momento desde **Calidad y Audio → Comprimir → Instalar FFmpeg**.

### Versión portable (alternativa)

También se publica **`Mai-Tape-X.Y.Z-win-x64.zip`**, que incluye la carpeta `app\` lista para ejecutar y un script `Instalar-MaiTape.cmd` opcional.

## Actualizaciones automáticas

- Mai-Tape revisa en segundo plano al iniciar si hay una nueva versión en GitHub Releases (puedes desactivar esta opción en **Atajos y General → Actualizaciones**).
- También puedes comprobar manualmente con el botón **Buscar ahora**.
- Si hay una versión nueva, aparecerá un aviso discreto en la barra lateral: al presionar **Actualizar**, Mai-Tape descarga el instalador, verifica su hash **SHA-256**, aplica la actualización y se vuelve a abrir automáticamente.

## Requisitos

- **Sistema operativo:** Windows 10 (2004 o superior) o Windows 11, 64 bits.
- **Video:** tarjeta gráfica compatible con codificación H.264 por hardware (AMD / NVIDIA / Intel) o respaldo automático por CPU.
- **Compresión de clips (opcional):** FFmpeg (incluido como opción tanto en el instalador como dentro de la app).

## Dónde se guardan tus datos

- **Clips:** `%UserProfile%\Videos\Mai-Tape` (configurable desde *Atajos y General*).
- **Configuración:** `%AppData%\Mai-Tape\config.json`
- **Registro de errores:** `%AppData%\Mai-Tape\logs\error.log`

## Compilar desde el código fuente

Requisitos para desarrollo: **.NET 10 SDK** (Windows) y opcionalmente **Inno Setup 6** para generar el instalador `.exe`.

```powershell
# Compilar en Release
dotnet build Mai-Tape\Mai-Tape.csproj -c Release

# Publicar paquete autocontenido + ZIP + SHA256SUMS.txt (+ instalador si Inno Setup 6 está instalado)
.\scripts\publish.ps1 -Version "1.2.0"
```

### Publicar una nueva versión en GitHub

El workflow [`.github/workflows/release.yml`](.github/workflows/release.yml) compila y publica automáticamente el instalador `.exe`, el `.zip` portable y `SHA256SUMS.txt` en GitHub Releases cada vez que subes un tag con formato `vX.Y.Z`:

```powershell
git tag v1.2.0
git push origin v1.2.0
```

## Licencia

Este proyecto se distribuye bajo la licencia **GNU General Public License v3.0 (GPLv3)**. Consulta el archivo [LICENSE](LICENSE) para más detalles.
