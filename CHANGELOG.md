# Historial de cambios

Todos los cambios importantes de MacDock se anotan aquí.

---

## [4.0.0] — 2026-12-04

Versión grande: funciones nuevas pensadas para trabajar, jugar y hacer streaming, sin afectar el rendimiento.

### ✨ Nuevo

- **Ventana de Preferencias nativa.** Reemplaza por completo el menú de PowerShell (`ajustes.ps1`).
  - Reúne todas las opciones del dock y los ajustes de Windows, organizados por secciones: Dock, Barra y ventanas, Teclado y atajos, Gaming y stream, Laptop, Windows y Actualizaciones.
  - Se abre desde el logo de la barra superior (*Preferencias de MacDock…*), el menú Inicio o el clic derecho del dock.
  - Los ajustes de Windows siguen usando la lógica de `ajustes.ps1`, con su respaldo y *Revertir todo*, pero ahora corren ocultos, sin consola.
  - Los perfiles **PC de escritorio**, **Laptop** y **Aspecto Mac** se aplican con un clic.
- **Ocultar MacDock en el stream.** El dock, la barra, los botones y los menús no aparecen en OBS, TikTok Live Studio ni grabaciones, pero tú los sigues viendo.
  - Viene desactivado. También los oculta de las capturas de pantalla (Recortes, Win + Shift + S).
- **Animaciones al ritmo del monitor** (60 / 144 / 165 / 240 Hz). Antes el límite era de unos 64 fps; ahora la velocidad de la animación es la misma sin importar los Hz.
- **CPU y GPU en la barra superior.** Muestra el uso de CPU y GPU, y la temperatura de la GPU NVIDIA (vía NVML, incluido en el driver).
  - Se pausa con juegos en pantalla completa, y un clic abre el Administrador de tareas.
- **Mission Control** (Ctrl + Alt + ↑ o esquina superior): todas las ventanas del monitor con miniaturas en vivo.
- **Launchpad** (Ctrl + Alt + L): todas tus apps a pantalla completa, con páginas y buscador.
- **Organizar ventanas** estilo macOS Sequoia:

  | Atajo | Acción |
  |---|---|
  | Ctrl + Alt + ← / → | Mitad izquierda / derecha |
  | Ctrl + Alt + Enter | Maximizar |
  | Ctrl + Alt + ↓ | Centrar |

- **Alt + Tab estilo Mac** (opcional, desactivado por defecto): una entrada por app, en orden de uso.
  - Usa un gancho de teclado en su propio hilo, que se quita por completo mientras juegas en pantalla completa.
- **Actualizaciones automáticas** desde GitHub Releases.
  - Busca una vez al día y nunca con un juego abierto.
  - Verifica la firma SHA-256 antes de abrir el instalador, y nunca instala sin tu confirmación.
- **Compilación y publicación automáticas** con GitHub Actions (`.github/workflows/build.yml`).
  - Compila en cada push. Al subir un tag `v*`, comprueba que coincida con la versión del ejecutable y publica el instalador y su `.sha256` en Releases.

### 🔧 Cambios

- `build.ps1` genera también `MacDock-Instalador.zip.sha256`.
- El instalador ofrece abrir **Preferencias** al terminar y crea el acceso *Preferencias de MacDock* en el menú Inicio; el acceso viejo *Ajustes de Windows* se elimina.
- `ajustes.ps1` agrega modos sin menú (`-Estado`, `-Aplicar`, `-Opcion`, `-SinReiniciarDock`) para que lo use la ventana de Preferencias.
- El instalador ya no se guarda en el repositorio (`descargas/`): ahora se publica en **Releases**, y el README apunta ahí.

---

## [3.9.1] — 2026-12-04

Revisión completa de rendimiento y corrección de errores, enfocada en no afectar los juegos.

### ⚡ Rendimiento

- **Botones de colores:** ya no reciben un aviso por cada movimiento del mouse en todo Windows, que con mouses de 1000–8000 Hz eran miles por segundo.
  - Ahora solo escuchan mientras arrastras o redimensionas una ventana, y solo de esa app.
  - En modo gaming se quitan **todos** los ganchos: 0 avisos hacia MacDock mientras juegas.
- **Botones de colores:** ya no abren el proceso de cada ventana 3–4 veces por segundo; esa revisión se hace una sola vez.
- **Dock:** dejó de crear y copiar un bitmap de 1–2 MB en cada frame. Ahora dibuja sobre una superficie persistente.
- **Dock:** los iconos se guardan ya escalados (tamaño normal y lupa), así que no se reescalan desde 256 px en cada frame.
- **Dock:** el ícono de Inicio y el reloj se dibujan una vez, y el reloj solo cuando cambia la hora.
- **Papelera:** Windows avisa cuando cambia, en lugar de consultar todos los discos cada 3 s, lo que despertaba los HDD y se trababa con unidades de red.
- **Memoria:** se eliminó el recorte de memoria cada 5 minutos, que causaba un tirón al volver a pasar el mouse por el dock.
- **Memoria:** el recolector de memoria ahora trabaja en segundo plano.

### 🐛 Correcciones

- **La barra de tareas de Windows vuelve sola** si MacDock se cae o se cierra a la fuerza, gracias a un proceso guardián que no usa CPU. También restaura el *ocultar automáticamente* original.
- **Fugas de memoria:** ahora se liberan los iconos de apps cerradas, los de la Papelera y los que se recargan. Antes se acumulaban unos 256 KB por cada app abierta.
- Los botones de una ventana de fondo ya no aparecen encima de la ventana de delante, y se ocultan si un PiP u otra ventana "siempre visible" los tapa.
- **Finder:** ya no se congela al abrirse con una unidad de red desconectada o un lector de tarjetas vacío.
- **Búsqueda** (Finder y Spotlight): ya funciona en carpetas con apóstrofe (ej. `D'Angelo`).
- **Miniaturas del Finder:** se detectan bien; antes había falsos positivos con extensiones como `.jp` o `.mp`.
- **Pilas:** se corrigió el error *"Parameter is not valid"*, y ya no se lee la fecha de cada archivo en cada repintado.
- `error.log` ya no crece sin límite (máximo ~1 MB, con rotación) y no repite el mismo error en bucle.
- **Laptops:** al enchufar vuelve la frecuencia de pantalla que tú tenías, en vez de forzar la máxima.
- Renombrar `MacDock.exe` ya no lo convierte por accidente en instalador.

### ⚙️ Ajustes de Windows (`ajustes.ps1`)

- **Plan de energía:** en CPUs **AMD Ryzen** usa el plan Balanceado, el que AMD recomienda para el boost y los núcleos preferidos.
- **Gráfica integrada:** la opción solo se ofrece en laptops, porque en un PC de escritorio empeoraría el rendimiento.
- **Optimizar para gaming:** ya no desactiva las *optimizaciones de pantalla completa* en todos los juegos, y conserva las opciones de DirectX que ya tuvieras (ej. AutoHDR).

### 📦 Repositorio

- `Connectivity.cs` y `Peripherals.cs` ya están en git: el proyecto compila desde un clon nuevo.
- `*.snk` (la clave privada de firma) está en `.gitignore`.
- El README se corrigió con el tamaño real del ejecutable y el consumo de memoria.
