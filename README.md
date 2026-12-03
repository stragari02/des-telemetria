# des-telemetry

Una app para Windows que te ayuda a **ver y controlar qué datos envía tu PC**, a **encontrar cosas sospechosas** y a **mantener el equipo limpio**. Antes de cambiar algo, la app guarda cómo estaba, así que **todo se puede deshacer**.

## Qué puedes hacer

**Privacidad**
- **Telemetría:** mira qué datos envían Windows y tus programas, y apágalo con un interruptor.
- **Red:** qué programas se conectan a Internet y a dónde. Puedes bloquear los que quieras.
- **Consultas DNS:** a qué páginas intenta conectarse cada programa.
- **Limpiador de metadatos:** quita la ubicación GPS y otros datos ocultos de tus fotos y documentos. Crea una copia limpia y no toca el original.
- **Privacidad en uso:** qué apps usaron tu cámara, micrófono o ubicación, y cuándo.

**Seguridad**
- **Persistencia:** todo lo que se abre solo al encender el equipo.
- **Endurecimiento:** una nota de 0 a 100 de las protecciones de Windows y cómo mejorarla.
- **Eventos de seguridad:** lo sospechoso que ha pasado en el equipo (cuentas nuevas, registros borrados…).
- **Escáner de red local:** qué aparatos hay en tu red y qué puertas tienen abiertas.
- **Analizador de archivos:** revisa tus descargas. Si encuentra un virus, puedes **desinfectarlo**, ponerlo en **cuarentena** o **eliminarlo**, y antes lo detiene si se está ejecutando.

**Sistema**
- **Limpiador de PC:** borra temporales y cachés que no sirven.
- **Espacio en disco:** archivos duplicados, carpetas vacías, archivos enormes y restos de proyectos viejos. También limpia otros Windows, Linux (WSL) o Docker que tengas en el equipo.
- **Accesos y rutas:** accesos directos rotos y carpetas que sobran en el PATH.
- **Salud del sistema:** estado de los discos, actualizaciones pendientes y errores graves de Windows.
- **Sesiones guardadas:** todo lo que ha cambiado la app, para deshacerlo cuando quieras.
- **Procesos:** qué se está ejecutando ahora y quién lo firmó.

**Apariencia**
- **Temas:** cuatro combinaciones de colores (Luna de Ciruela, Niebla de Fiordo, Brote de Ámbar y Grulla de Papel).

## Cómo empezar

Necesitas Windows 10 u 11. Para compilar la app hace falta el [SDK de .NET 8](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
.\App.ps1          # compila la app la primera vez y la abre
.\App.ps1 -Admin   # lo mismo, con permisos de administrador
```

Sin permisos de administrador la app funciona igual, pero algunas cosas del sistema solo se pueden ver, no cambiar. El botón de arriba a la derecha la vuelve a abrir como administrador.

¿Prefieres la consola? También hay scripts sin ventana:

```powershell
.\Auditar.ps1           # revisa el equipo y crea un informe (no cambia nada)
.\Aplicar.ps1 -WhatIf   # muestra lo que cambiaría, sin cambiarlo
.\Aplicar.ps1           # aplica los ajustes recomendados (guarda un respaldo)
.\Revertir.ps1          # deshace el último cambio
```

## ¿Es seguro?

- **Siempre se puede volver atrás.** Antes de cada cambio se guarda el estado anterior. Lo deshaces desde «Sesiones guardadas» o con `Revertir.ps1`.
- **No borra tus cosas sin avisar.** Lo que elimina va a la papelera; solo los temporales y las cachés se borran directamente, porque los programas los vuelven a crear.
- **No desinstala programas** ni toca el antivirus de Windows ni Windows Update.
- **No tiene telemetría** ni envía tus datos a ningún servidor.
- **Tus datos se quedan en tu PC.** Respaldos, resultados de análisis, cuarentena e informes se guardan en carpetas locales que nunca se suben a este repositorio (ver `.gitignore`).

## Cómo está organizado

| Carpeta o archivo | Qué es |
|---|---|
| `app/DesTelemetria.App/` | La app (WinUI 3 y .NET 8) |
| `lib/` | El motor que usan los scripts de PowerShell |
| `catalogo.json` | Los ajustes que se revisan. Tiene dos partes: **Controles**, que valen para cualquier equipo, y **Reglas**, que solo se activan si la app encuentra ese programa o fabricante en tu equipo (por ejemplo, los consejos de Dell solo aparecen si tienes software de Dell). Para añadir un ajuste, agrega una entrada en la parte que corresponda |
| `firmas.json` | Pistas para reconocer la telemetría de las apps |
| `Auditar.ps1`, `Aplicar.ps1`, `Revertir.ps1`, `App.ps1` | Los scripts |

## Créditos

Los iconos son de [Font Awesome Free](https://fontawesome.com) 7.3.1: iconos con licencia CC BY 4.0 y fuentes con SIL OFL 1.1. Detalle en `app/DesTelemetria.App/Assets/FontAwesome/LICENSE.txt`.
