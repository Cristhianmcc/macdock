<div align="center">

<img src="docs/img/carpeta.png" width="96" alt="MacDock">

# MacDock

**Convierte tu Windows 10/11 en algo que se ve y se siente como macOS, sin instalar programas pesados.**

Dock con efecto lupa · Launchpad · Cmd+Tab · Widgets · Barra superior · Finder · Spotlight · Quick Look · Botones de colores · Más batería

~**15–20 MB de RAM** en total · ~0 % de CPU en reposo · Sin administrador · 100 % reversible

[**⬇️ Descargar el instalador**](descargas/MacDock-Instalador.zip) · [¿Qué hace?](#qué-incluye) · [Instalar](#instalación) · [Desinstalar](#desinstalar) · [Preguntas](#preguntas-frecuentes)

<img src="docs/img/dock.png" alt="Dock de MacDock">

</div>

---

## ¿Qué es?

MacDock es **un solo programa pequeño (~350 KB)** hecho en C# con el compilador que **ya trae Windows** (.NET Framework). No usa Electron, ni Rainmeter, ni programas de terceros, y no inyecta código en otras apps.

Incluye además un **menú de ajustes** (un script de PowerShell) que cambia la configuración de Windows para que se vea como un Mac y para que **la batería dure más**. Todo lo que cambia se guarda en un respaldo y se puede deshacer con una tecla.

> ⚠️ **Proyecto independiente.** No está afiliado ni respaldado por Apple. No usa imágenes, fuentes ni iconos de Apple: todo (iconos, cursor, fondos) está dibujado por código o es software libre.

---

## Qué incluye

### 🧲 Dock estilo Mac
- Tus apps con sus **iconos reales**, **efecto lupa** al pasar el mouse y un **puntito** bajo las que están abiertas.
- **Rebote** al abrir una app. Clic para abrir, traer al frente o minimizar. Arrastra para reordenar.
- **Arrastra una app al dock** para fijarla, o fíjala en la barra de Windows: aparece sola.
- **Suelta archivos en el dock:** en la Papelera se borran (se pueden recuperar), en una app se abren con ella y en Descargas o Escritorio se mueven ahí.
- Se **esconde solo** cuando una ventana lo tapa: lleva el mouse al borde de abajo y aparece deslizándose.
- La barra de tareas de Windows se oculta (vuelve sola si cierras el dock).

### 📚 Pilas (Stacks)
- **Escritorio** y **Descargas** como pilas: un panel con tus archivos agrupados (Hoy, Ayer, Esta semana…), con **miniaturas** y **buscador**.
- **Entra en las carpetas** sin salir de la pila, **arrastra archivos** a cualquier app y usa **Espacio** para la vista rápida.
- **Aviso de descargas:** el icono rebota y muestra un numerito con lo nuevo.

### 🔝 Barra superior

<img src="docs/img/barra-superior.png" alt="Barra superior">

- Menú del sistema (Inicio, Configuración, Suspender, Reiniciar, Apagar, Bloquear).
- Nombre de la **app activa** (minimizar, maximizar, cerrar).
- La **batería muestra un rayo** al conectar el cargador, al instante.
- **Apps en segundo plano en la barra**, como en Mac: los iconos de la bandeja (Claude, Drive, OneDrive…) van directo en la barra superior, de un solo color, con un menú al darles clic (abrir, su menú propio, forzar cierre). Las que no caben quedan en **»**.
- **⌃ iconos de la bandeja** (antivirus, VPN, Drive…), **luna/sol** para modo oscuro/claro, Wi-Fi, volumen, batería y fecha/hora.

### 🗂️ Finder

<img src="docs/img/finder.png" width="720" alt="Finder">

- Explorador de archivos propio: barra lateral con favoritos, vista de **iconos con miniaturas** o de **lista**, **ordenar** por nombre/fecha/tipo/tamaño y buscador.
- Copiar, cortar, pegar, renombrar, papelera, arrastrar y soltar, **Quick Look** y "Abrir terminal aquí".
- Se actualiza solo cuando cambia la carpeta. Solo usa memoria mientras está abierto.

### 🚀 Launchpad (icono del dock o Alt + Shift + Espacio)
- **Todas tus apps** en una cuadrícula a pantalla completa sobre tu fondo desenfocado, incluidas las de la Tienda (Calculadora, Configuración, Fotos…).
- **Páginas** con puntitos abajo: cambia con la rueda del mouse, deslizando en el trackpad, arrastrando o con las flechas.
- **Escribe para buscar** en cuanto se abre; **Enter** abre la primera app y **Esc** borra la búsqueda o cierra.
- Clic en un espacio vacío para cerrar, como en Mac. Solo usa memoria mientras está abierto.
- También está en el menú Inicio como **Launchpad**. Clic derecho en su icono del dock → "Menú Inicio de Windows" si lo necesitas.

### ⌘ Selector de apps estilo Cmd + Tab (Alt + Tab)
- **Un icono por app**, no por ventana, de la más reciente a la más antigua. Un toque rápido de Alt + Tab te regresa a la app anterior sin mostrar el panel.
- Mientras mantienes **Alt**: **Tab** / **Shift + Tab** o las flechas para moverte, **Q** cierra la app, **H** la minimiza y **Esc** cancela. También puedes elegir con el mouse.
- Al soltar Alt, la app elegida pasa al frente **con todas sus ventanas**.
- **Ctrl + Alt + Tab** sigue abriendo el selector de Windows, y se puede apagar en Opciones del dock.

### 🧩 Widgets en el escritorio
- **Reloj**, **calendario**, **batería**, **sistema** (procesador y memoria), **notas**, **concentración** y **música**, con aspecto de vidrio, en modo claro u oscuro según Windows.
- Viven **pegados al escritorio**: detrás de tus ventanas, y siguen ahí con Win + D.
- **Arrástralos** a donde quieras (se acomodan alineados y recuerdan su lugar). Clic en Notas para escribir.
- Clic derecho en un widget para quitarlo o agregar otros. También en Opciones del dock → Widgets en el escritorio.
- No usan internet y casi no gastan: cada uno se redibuja solo cuando cambia lo que muestra.

### 🔔 Centro de Notificaciones (estilo Big Sur)
- **Clic en la fecha y hora** de la barra superior: entra un panel desde la derecha con el día de hoy y los widgets (calendario, reloj, batería, sistema y notas).
- **Música**: qué está sonando (Spotify, YouTube Music en el navegador, Apple Music, VLC…) con portada y controles, usando la API oficial de Windows. El Centro de Control usa lo mismo.
- **Concentración (Pomodoro)**: concentración, descanso y descanso largo, aviso al terminar cada fase y, si quieres, "No molestar" mientras te concentras. Clic en el widget para abrir su ventana: tiempos y rondas a tu gusto, **lista de tareas** (cada concentración terminada le suma un pomodoro a la tarea elegida) y cuántos llevas hoy.

### 🩺 Optimizar la compu
- Menú del dock → **Optimizar la compu…**: revisa de un vistazo el modo de energía, las apps que arrancan solas (las apagas con un interruptor), el espacio en disco, apps que se quedan gastando procesador, la memoria, los archivos temporales (se limpian con un clic) y cuánto tiempo lleva prendida la compu. Nada se borra ni se cambia sin preguntarte.
- **Aviso de app glotona** (opción, prendida): si una app de fondo se queda gastando mucho procesador por un par de minutos, te avisa; con un clic abres "Optimizar" para cerrarla.
- **Limpieza semanal** (opción, prendida): una vez por semana borra solo los archivos temporales de más de 3 días.

### 🎮 Modo juego (como el de macOS)
- MacDock reconoce los juegos (Steam, Epic, Riot, Xbox, GOG, EA, Ubisoft, Roblox, Minecraft…) aunque no estén en pantalla completa, y nunca les pone nada encima ni los mueve: ya no te sacan del juego.
- Mientras juegas o ves algo a pantalla completa: el dock, la barra y los widgets se detienen, los atajos de MacDock se apagan (el juego recibe sus teclas) y los avisos (concentración, alarmas) esperan a que termines.
- **El juego primero** (opción, prendida): el juego recibe un poco más de prioridad, con cargador se usa el plan de alto rendimiento si tu compu lo tiene, y las apps de fondo con ventana (navegadores, WhatsApp…) pasan a modo eficiencia. La música y las llamadas no se tocan. Al salir del juego, todo regresa como estaba.
- **Mis juegos…**: si alguno no se reconoce solo, agrega el nombre de su programa.

### 🧩 Iconos parejos como en Mac
- Todos los iconos del dock ocupan el mismo espacio, y los de programas viejos (sin icono grande) van sobre una placa redondeada clara, como hace macOS.

### 🪶 Modo ligero
- Menú del dock → Opciones del dock → **Modo ligero (para compus lentas)**: apaga el efecto lupa, los saltos de los iconos, las vistas previas de ventanas, los widgets y los botones de Mac. Tus ajustes no se pierden: al apagarlo todo regresa como estaba.

### 🔴🟡🟢 Botones de Mac por app
- Menú del dock → Opciones → **Elegir apps con botones de Mac…**: prende o apaga los botones (y el borde redondeado estilo Mac) en cada app, como Chrome, Brave, VS Code o Steam.
- Dos formas: **en todas menos las que apagues**, o **solo en las que elijas**. Los cambios se ven al instante.
- Extras como en Mac (cada uno se puede apagar): **menú del botón verde** al dejar el mouse encima (llenar, centrar, mitad izquierda o derecha), **animación al minimizar** (la ventana cae hacia el dock) y **doble clic en la barra para minimizar**.

### ⏰ Reloj (como el de macOS Ventura)
- Clic en el widget del reloj: **Reloj mundial** (ciudades con su hora y si allá ya es mañana), **Alarmas** (una vez, diario o lunes a viernes), **Cronómetro** con vueltas y **Temporizador**.
- Las alarmas y el temporizador suenan aunque cierres la ventana, mientras MacDock esté abierto.
- Botón para ver las notificaciones de Windows, **Configurar** (abre los ajustes de notificaciones de Windows, como en Mac) e interruptor de **No molestar**. Windows no deja que otros programas lean tus notificaciones, por eso no se muestran dentro.

### 📊 Monitor de Actividad (memoria por app)
- Ve **qué app usa tu RAM**: los procesos se agrupan por app (Chrome = una fila aunque tenga 40 procesos) y los navegadores internos que usan WhatsApp, Claude o Teams se suman a su app.
- Resumen arriba: **tus apps, Windows, memoria comprimida y libre**, gráfica de **presión de memoria** y una frase sencilla que dice si va bien o está llena.
- Clic en una app para ver cada proceso; **Cerrar app** o **Forzar cierre** (este pide confirmación).
- Se abre desde el menú del dock, Launchpad, Spotlight o con clic en el widget de Sistema. Solo trabaja mientras está abierto.

### 🔍 Spotlight (Alt + Espacio)

<img src="docs/img/spotlight.png" width="640" alt="Spotlight">

- Busca **apps** (también las de la Tienda), **archivos y carpetas** (usa el índice que Windows ya tiene), **ajustes** de Windows y hace **cálculos** (`25*4` → `100`).

### 👀 Quick Look (Espacio)
- Selecciona un archivo y presiona **Espacio**: vista previa grande de fotos, texto y código, y PDF/Word/Excel con los visores de Windows. Funciona en el Finder, en las pilas **y en el Explorador de Windows**.

### 🔴🟡🟢 Botones de ventana estilo Mac
- Los botones de cerrar, minimizar y maximizar se muestran como los de Mac en **todas las ventanas**: a color en la ventana activa y en gris en las demás.
- Es una capa encima de los botones de Windows: **no modifica las apps**.

### 🎨 Apariencia
- Acento azul, **cursor estilo Mac** (dibujado por código, nítido en cualquier tamaño), fuente **Inter** (libre, muy parecida a la de Mac), letras suavizadas y sin sonidos del sistema.
- **Fondos aurora** que cambian con la hora del día (amanecer, día, atardecer, noche), también en la pantalla de bloqueo.
- **Fondos en pixel art**: **Universo pixel** (nebulosa, planeta con anillos, luna, estrella fugaz) **Ciudad neón** (ciudad cyberpunk con letreros de neón, sol retro y lluvia de noche), **Azotea con gato** (la ciudad desde una azotea, nubes grandes y ventanas encendidas) y **Ciudad y montaña** (montaña nevada, estanque, farol de piedra y un arce rojo). Originales, dibujados por código, también con sus 4 versiones según la hora. Clic derecho en el dock o en el escritorio → **Fondos de MacDock** (al elegir uno, cambia solo con la hora). En **Mis imágenes…** pones tus propias imágenes, una para amanecer, día, atardecer y noche (con opción para que el pixel art se vea nítido); "Volver a mi fondo anterior" regresa el tuyo.
- **Carpetas azules**, Explorador con iconos grandes, menú Inicio más limpio y escritorio limpio (iconos ocultos, accesibles desde la pila).
- **Esquinas activas:** lleva el mouse a una esquina para ver todas las ventanas o el escritorio.
- **Clic derecho en el escritorio** con estilo Mac, que incluye todas las opciones de Windows (Nuevo, Pegar, Git, NVIDIA…).

<img src="docs/img/fondos.png" alt="Fondos dinámicos">

<img src="docs/img/cursor.png" alt="Cursor">

### 🔋 Batería y rendimiento
| Ajuste | Qué hace |
|---|---|
| Pantalla a 60 Hz con batería | Automático: máxima frecuencia enchufado y 60 Hz con batería (lo que más gasta). |
| Sin Turbo con batería | El procesador no se dispara: menos calor, bastante más autonomía. |
| App Nap | Las apps que no estás usando pasan a modo eficiencia (nunca las que están sonando). |
| Pantalla y suspensión | Con batería: atenúa al minuto, apaga a los 3 y duerme a los 15 (muchas PCs vienen con 2 horas). |
| Hibernar al cerrar la tapa | Con batería, no gasta nada mientras está cerrada. |
| Ahorro de energía al 40 % | Se activa antes (Windows trae 20–30 %). |
| Apps en segundo plano, Game Bar | Dejan de correr y de grabar escondidas. |
| Apagar Docker/WSL | Un clic en el dock libera la RAM y la batería que usa su máquina virtual. |

---

## Consumo

| | RAM | CPU |
|---|---|---|
| Dock + barra superior + botones + Spotlight (en reposo) | **~15–20 MB** | ~0 % |
| Finder / Quick Look | solo mientras están abiertos | — |
| Ajustes de Windows | **0 MB** (es configuración) | — |

Para comparar: un dock basado en Electron suele usar entre 100 y 300 MB.

---

## Instalación

1. [**Descarga el zip**](descargas/MacDock-Instalador.zip) y descomprímelo.
2. Doble clic en **`Instalar MacDock.exe`** y acepta.
   - Si aparece **"Windows protegió su PC"**, haz clic en **Más información → Ejecutar de todas formas**. Solo sale en las compilaciones sin firma digital; las versiones publicadas con firma pasan directo. El código está completo aquí para que lo revises, y el zip trae su huella **SHA256** para comprobar que nadie lo alteró (ver [Firma digital y antivirus](#firma-digital-y-antivirus)).
3. Al terminar te pregunta si quieres abrir los **Ajustes de Windows**:
   - Escribe **`A`** para la batería y la velocidad recomendadas.
   - Escribe **`M`** para todo el aspecto Mac.
   - O elige por número solo lo que quieras.
4. Listo. El dock arranca solo cada vez que enciendes la PC.

**Requisitos:** Windows 10 u 11 de 64 bits. Nada más: .NET Framework 4 ya viene con Windows.

---

## Desinstalar

Cualquiera de estas opciones deja **Windows exactamente como estaba** (barra de tareas, tema, ajustes, fuente, cursor y fondos):
- Doble clic en **`Desinstalar MacDock.exe`**.
- Menú Inicio → **Desinstalar MacDock**.
- Configuración → Aplicaciones → Aplicaciones instaladas → **MacDock** → Desinstalar.

¿Solo quieres deshacer los ajustes? Abre "Ajustes de Windows (bateria y mas)" y escribe **`R`**.

---

## Atajos

| Atajo | Acción |
|---|---|
| **Alt + Espacio** | Spotlight |
| **Alt + Shift + Espacio** | Launchpad |
| **Alt + Tab** | Selector de apps (Q cierra, H minimiza, Esc cancela) |
| **Espacio** | Quick Look del archivo seleccionado |
| **Win + V** | Historial del portapapeles (se activa en los ajustes) |
| **Shift + clic derecho** | Menú completo de Windows |
| Esquina superior | Ver todas las ventanas |
| Esquina inferior izquierda | Escritorio |
| Finder: **Ctrl+1 / Ctrl+2** | Vista de iconos / lista |
| Finder: **Ctrl+Shift+.** | Mostrar archivos ocultos (que empiezan con punto) |

---

## Preguntas frecuentes

**¿Es seguro?**
Sí. No se inyecta en otras apps, no modifica archivos de Windows y no necesita administrador. La única excepción es el ajuste opcional de **carpetas azules**, que pide permiso una vez porque el icono de carpeta es de todo el sistema. Antes de cambiar algo guarda un respaldo, y el desinstalador lo restaura.

**¿Por qué no se cambian los menús o botones *dentro* de cada app?**
Eso solo se logra inyectando código en cada programa, y es lo que vuelve inestable a Windows y hace saltar a los antivirus. MacDock prefiere capas por encima y configuración oficial de Windows.

**¿Funciona en varias pantallas?**
El dock y la barra superior van en la pantalla principal.

**Al encender, tarda unos segundos en aparecer el estilo.**
Es normal: Windows arranca los programas de inicio unos segundos después de mostrar el escritorio.

**Algo no se ve bien.**
Clic derecho en el dock → **Opciones del dock**: cada función se puede apagar por separado. Y si algo falla, la barra de Windows vuelve sola.

---

## Firma digital y antivirus

MacDock no es un virus, pero **un `.exe` sin firma digital y sin versión en sus propiedades se parece demasiado a un binario anónimo** para los antivirus. Eso, más un puñado de cosas que el programa hace de verdad (poner una entrada de inicio, ocultar la barra de tareas, escuchar el teclado para el atajo de Spotlight, ejecutar un script de ajustes), da un puntaje alto en los modelos de Windows Defender y de vez en cuando sale un aviso.

Lo que ya está hecho en el código y en el build:

- El ejecutable declara **fabricante, producto, versión y copyright** (antes decía `0.0.0.0` y nada más).
- Declara su **manifiesto**: que no pide administrador (`asInvoker`) y para qué versiones de Windows está hecho.
- `build.ps1` sabe **firmar** el instalador y el desinstalador con un certificado de firma de código, y publica la huella **SHA256** del zip.
- Las versiones se firman con **SignPath Foundation**, el programa de firma gratuita para proyectos de código abierto (solicitud en trámite).

Lo que hay que hacer para que pase de frente en cualquier PC está en [docs/firma-y-antivirus.md](docs/firma-y-antivirus.md): cómo firmar, cómo pedirle a Microsoft que corrija el falso positivo y la lista de comprobación antes de publicar cada versión.

---

## Compilar desde el código

No necesitas Visual Studio:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Con firma digital (recomendado para publicar):

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1 -Version 3.8.1 -Firmar
```

| Parámetro | Para qué |
|---|---|
| `-Version 3.9.0` | Cambia la versión en las propiedades del exe (por defecto toma la de `src/AssemblyInfo.cs`). |
| `-Firmar` | Firma con el certificado de firma de código instalado en el equipo. |
| `-Pfx ruta -PfxPassword clave` | Firma con un `.pfx` en vez de un certificado instalado. |
| `-Thumbprint ...` | Elige un certificado concreto del almacén. |

El resultado queda en `dist\` y en `descargas\MacDock-Instalador.zip`, junto a `MacDock-Instalador.zip.sha256`.

| Archivo | Qué es |
|---|---|
| `src/Dock.cs` | El dock, las pilas, soltar archivos, los atajos y las opciones |
| `src/MenuBar.cs` | La barra superior |
| `src/Finder.cs` | El explorador de archivos |
| `src/Spotlight.cs` | El buscador (Alt + Espacio) |
| `src/Launchpad.cs` | Launchpad: todas las apps a pantalla completa |
| `src/AppSwitcher.cs` | El selector de apps estilo Cmd + Tab (Alt + Tab) |
| `src/Widgets.cs` | Los widgets del escritorio (reloj, calendario, batería, sistema, notas) |
| `src/MacWindow.cs` | Base de las ventanas estilo Mac (botones, tarjetas, pestañas) |
| `src/FocusWindow.cs` | La ventana de Concentración con tareas |
| `src/ClockApp.cs` | El Reloj: reloj mundial, alarmas, cronómetro y temporizador |
| `src/NotificationCenter.cs` | Centro de Notificaciones (clic en la fecha) |
| `src/ActivityMonitor.cs` | El Monitor de Actividad (memoria por app) |
| `src/Wallpapers.cs` | Los fondos dibujados por código: aurora, universo pixel y ciudad neón |
| `src/AppIndex.cs` | La lista de apps instaladas que comparten Launchpad y Spotlight |
| `src/QuickLook.cs` | La vista rápida (Espacio) |
| `src/MacButtons.cs` | Los botones de colores sobre las ventanas |
| `src/Stack.cs` | Las pilas del Escritorio y Descargas |
| `src/ShellMenu.cs` | El menú del escritorio con las opciones reales de Windows |
| `src/Saver.cs` | App Nap y esquinas activas |
| `src/Setup.cs` | El instalador y desinstalador |
| `src/ajustes.ps1` | El menú de ajustes de Windows (batería, aspecto, privacidad) |
| `src/cursor-mac.ps1` | El generador del cursor |
| `src/AssemblyInfo.cs` | Fabricante, producto, versión y copyright del ejecutable |
| `src/app.manifest` | Manifiesto: sin administrador, compatible con Windows 10/11 |

---

## Créditos y licencia

- Código: **MIT** — ver [LICENSE](LICENSE).
- Fuente **Inter** © The Inter Project Authors, licencia **SIL Open Font License 1.1** ([src/fonts/OFL.txt](src/fonts/OFL.txt)).
- Hecho con ❤️ por [Cristhianmcc](https://github.com/Cristhianmcc).
- Centro de Control, vistas previas del dock, multi-monitor y modo juego: aporte de Franco Pantoja ([PR #1](https://github.com/Cristhianmcc/macdock/pull/1)), integrado sin la exclusión de Windows Defender. Si te sirvió, deja una ⭐ y compártelo.
