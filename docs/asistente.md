# Asistente (chatbot) y contrato de Assistant.Api

Implementación del chatbot descrito en [diseno-y-decisiones.md](diseno-y-decisiones.md) («Chatbot con tool calling»). El modelo de lenguaje no calcula ni escribe SQL: elige una función de consulta, el código la ejecuta con los datos del hogar y el modelo solo redacta la respuesta.

## Arquitectura

```
Front (Blazor) ──JWT + X-Hogar-Id──▶ Assistant.Api ──JWT + X-Hogar-Id──▶ Core.Api ──▶ Postgres (RLS + filtro por hogar)
                                          │
                                          └──▶ Proveedor de modelo: Cloudflare Workers AI (producción) o API de Anthropic (Messages)
```

- **Sin acceso propio a la base de datos.** Assistant.Api no tiene cadena de conexión: consulta `GET /api/miembros`, `/api/categorias`, `/api/gastos`, `/api/resumen` y `/api/liquidacion` de Core.Api reenviando el JWT de la persona y su `X-Hogar-Id`. La multitenencia (RLS y filtro global por `hogar_id`) la sigue aplicando Core.Api; el asistente nunca ve datos de otro hogar aunque el modelo lo pidiera.
- **Autenticación.** `MiParte.Auth` valida el JWT de Supabase igual que en Core.Api (`Supabase__Url`, `Supabase__JwtSecret`).
- **Hogar.** La cabecera `X-Hogar-Id` es obligatoria. Antes de llamar al modelo se hace una consulta a Core.Api con ese hogar: si la persona no es miembro activo, 403 y el modelo no se invoca.
- **Cliente del modelo.** `IClienteModelo` abstrae el proveedor. `Asistente__Proveedor` elige `ClienteAnthropic` (SDK oficial, `Anthropic` en NuGet, por defecto) o `ClienteWorkersAi` (Cloudflare Workers AI, REST `/ai/run/{modelo}`, cuota gratuita diaria; Cloudflare dice no usar el contenido para entrenar ni conservarlo más allá de la petición). Modelo por defecto `claude-sonnet-5-5`, configurable con `Asistente__Modelo`. **Streaming**: `POST /api/chat/stream` entrega el texto en vivo (SSE). Con Anthropic el texto llega según se genera (`CreateStreaming`); con Workers AI, o cualquier proveedor sin streaming real, la respuesta llega de una vez (el método por defecto de `IClienteModelo`).
- **Notas de voz.** `POST /api/chat/audio` convierte una grabación en texto con `ITranscriptor` (Whisper en Cloudflare Workers AI, `Asistente__CloudflareModeloVoz`, con la misma cuenta y el mismo token que el chat de Workers AI, sea cual sea `Asistente__Proveedor`). No llama al modelo del chat ni escribe nada: el texto vuelve al cuadro del chat para que la persona lo revise y lo envíe como cualquier pregunta. El audio solo vive en memoria durante la petición: no se guarda ni se registra.
- **Tickets.** `POST /api/chat/ticket` lee la foto de un ticket con `ILectorTickets` (modelo de visión de Workers AI, `Asistente__CloudflareModeloVision`, por defecto Llama 4 Scout) y devuelve un borrador como el de `proponer_gasto`. No escribe nada y la foto no se guarda: solo vive en memoria durante la petición.
- **Solo lectura, más un borrador.** Las cinco funciones de consulta no modifican nada. `proponer_gasto` solo prepara un borrador: no escribe. **La única escritura es `POST /api/chat/confirmar-gasto`**, que llama la persona con su botón «Confirmar» (una segunda llamada, nunca la propuesta del modelo). Guarda el gasto en Core.Api con el JWT y el hogar de la persona, así que Core aplica sus permisos (`gastos.crear`) y sus reglas. La categoría y el perfil son los marcados como predeterminados para gastos **en ese momento** (el cliente no los envía; sin exactamente uno de cada, 409). El pagador lo elige la persona al confirmar. La petición lleva `X-Origen: asistente` y Core registra el alta con origen `asistente` en la auditoría (el autor sigue siendo quien confirma; la cabecera es una etiqueta del cliente, no una prueba de origen).

## Funciones de consulta

| Función | Argumentos | Fuente en Core.Api |
|---|---|---|
| `gasto_total` | `categoria?` (incluye subcategorías), `persona?`, `mes?`, `anio?` (sin mes suma el año) | `GET /api/gastos?mes=` (12 llamadas si es el año entero) |
| `gasto_por_categoria` | `mes`, `anio?` | `GET /api/resumen` |
| `balance_mes` | `mes`, `anio?` | `GET /api/resumen` (pagado, asumido y diferencia por miembro) |
| `liquidacion_mes` | `mes`, `anio?` | `GET /api/liquidacion` (nombres en lugar de ids) |
| `comparar_meses` | `mes_a`, `anio_a?`, `mes_b`, `anio_b?` | `GET /api/resumen` de ambos meses |
| `proponer_gasto` | `importe` (> 0, máx. 2 decimales), `concepto` (máx. 200), `fecha` (`AAAA-MM-DD`, obligatoria: no se supone) | `GET /api/categorias` y `GET /api/perfiles`; solo lee. Devuelve el borrador (categoría y perfil predeterminados); si no hay exactamente uno de cada, error para que el modelo lo explique |

Reglas del diseño que se cumplen en código: si falta el año se asume el en curso (o el anterior si el mes aún no ha llegado) y el resultado lleva `anioAsumido: true` para que el modelo lo diga; si la pregunta no encaja en ninguna función, el prompt del sistema obliga a decirlo en vez de improvisar. Los argumentos del modelo se validan como entrada no fiable; un error de validación vuelve al modelo como resultado de herramienta con `is_error` para que se lo explique a la persona.

## Protección frente a prompt injection y abuso

- **Los datos son datos.** Los resultados de las funciones viajan siempre como `tool_result` dentro de `{"datos": ...}`, nunca en el prompt del sistema, y las instrucciones del sistema dicen que nombres, categorías y conceptos son texto escrito por usuarios que no debe obedecerse. Los textos de la base de datos se limpian (sin caracteres de control, máximo 60 caracteres) antes de volver al modelo; los conceptos de los gastos ni siquiera se envían.
- **Superficie mínima.** El modelo dispone de cinco funciones de lectura y de `proponer_gasto`, que solo devuelve un borrador; ninguna escribe. Una inyección que tuviera éxito podría como mucho proponer un gasto, que la persona ve, confirma o descarta. El alta nunca depende del texto del modelo: solo `POST /api/chat/confirmar-gasto` escribe, y lo llama la persona. Ni el importe ni la fecha ni el reparto los fija el modelo: los revisa la persona en la tarjeta del borrador.
- **El historial del cliente es de la persona.** Solo se aceptan roles `user` y `assistant` (otro rol da 400), con máximo `Asistente__MaxMensajes` (20) mensajes de `Asistente__MaxCaracteresMensaje` (1500) caracteres; el último debe ser de `user`.
- **Bucle acotado.** Máximo 5 vueltas y 8 llamadas a funciones por pregunta (`Asistente__MaxIteraciones`, `Asistente__MaxLlamadasHerramienta`); `max_tokens` 1024 por turno.
- **Coste.** Límite de `Asistente__MensajesPorMinuto` (10) preguntas por usuario y de 60 peticiones por minuto en total (429 con `Retry-After`); cuerpo máximo 64 KB. Además hay un tope diario (día UTC) de `Asistente__PreguntasPorDia` (100) preguntas por usuario y `Asistente__PreguntasPorDiaGlobal` (2000) entre todos, que también responde 429: el registro es gratuito y la cuenta demo es pública, así que el límite por minuto no acota el gasto sostenido. La cuenta se lleva en memoria (`CuotaDiaria`): se reinicia con el proceso y es por instancia; confirmar un gasto no consume. Conviene fijar también un límite de gasto en la consola del proveedor. Las peticiones sin sesión se cuentan por IP, que tras el proxy de Render es la del cliente solo con `ProxyInverso__*` configurado (ver Configuración).
- **Secretos.** `ANTHROPIC_API_KEY` solo se lee del entorno (nunca de `appsettings` ni del repo); no se registra en logs ni en errores. Los fallos del proveedor llegan a la persona como un 503 genérico.
- **Front.** Las respuestas se pintan como texto (Blazor escapa; no hay `MarkupString`), la CSP sigue sin scripts en línea y solo añade el origen del asistente a `connect-src` (`ASSISTANT_URL`).
- **Denuncias.** Cada respuesta del asistente lleva un botón «Denunciar respuesta» (Google Play lo exige a las apps con contenido generado por IA). Envía la pregunta y la respuesta al buzón de contacto de Core.Api (`POST /api/contacto`, motivo `denuncia-ia`, con el correo de la sesión), porque la conversación no se guarda en el servidor; lo gestiona `ModeloDenunciaRespuesta` en el front.

## Contrato HTTP

Base local: `http://localhost:5002` (tanto con `dotnet run` como con docker compose). Errores como en Core.Api: `{ "error": "mensaje en español" }`.

### `GET /health`
Sin autenticación: `{ "service": "assistant", "status": "ok" }`.

### `POST /api/chat`
Cabeceras: `Authorization: Bearer <access_token>` y `X-Hogar-Id: <guid>`.

```json
{ "mensajes": [
  { "rol": "user", "texto": "¿Cuánto gasté en alimentación en junio?" }
] }
```
```json
{ "respuesta": "En junio (2026) el hogar gastó 412,30 € en Alimentación.", "herramientas": ["gasto_total"] }
```

`mensajes` es el historial reciente en orden cronológico (el cliente lo guarda; el servidor no tiene estado). `herramientas` lista las funciones consultadas, para mostrarlas a la persona.

| Código | Cuándo |
|---|---|
| 200 | `ChatResponse` |
| 400 | Falta o es inválido `X-Hogar-Id`; conversación vacía, rol no permitido, último mensaje que no es de `user`, mensaje vacío o demasiado largo |
| 401 | Sin token válido, o Core.Api lo rechaza por caducado |
| 403 | La persona no es miembro activo de ese hogar |
| 413 | Cuerpo mayor que `Asistente__MaxCuerpoBytes` |
| 429 | Demasiadas preguntas por minuto |
| 502 | Core.Api no responde (el asistente no inventa cifras: no contesta) |
| 503 | El modelo no está disponible o falta `ANTHROPIC_API_KEY` |

`ChatResponse.borrador` es el gasto propuesto en esa respuesta (`BorradorGastoDto`: `importe`, `concepto`, `fecha`, `categoria`, `perfil`) o `null`. Nada está guardado todavía.

### `POST /api/chat/stream`
Misma petición que `/api/chat` y mismas cabeceras y errores (400, 401, 403, 429, 413 antes de empezar). Respuesta `text/event-stream` con eventos en orden:

- `event: texto` con `data: {"texto": "..."}`: trozos de la respuesta según se generan. El cliente los muestra en vivo.
- `event: fin` con `data:` igual a la `ChatResponse` completa. Es la respuesta definitiva: si difiere de los trozos, manda esta.
- `event: error` con `data: {"error": "..."}`: solo si el fallo llega ya empezado el flujo. Antes de empezar, el error es una respuesta JSON normal con su código.

La conversación no se guarda en el servidor; el historial lo manda el cliente igual que en `/api/chat`.

### `POST /api/chat/audio`
Cabeceras: `Authorization`, `X-Hogar-Id` y `Content-Type` con el formato de la grabación. El cuerpo es el fichero de audio tal cual (no multipart). Formatos admitidos: `audio/webm`, `audio/ogg` y `audio/mp4` (los parámetros como `codecs=opus` se ignoran), que son los que graba `MediaRecorder` en Chrome/Edge, Firefox y Safari. Además de la cabecera se comprueba la firma del contenedor (EBML, `OggS` o caja `ftyp`).

```json
{ "texto": "Doce euros de café hoy" }
```

El texto llega sin caracteres de control, con los espacios normalizados y recortado a `Asistente__MaxCaracteresMensaje`. Cada transcripción cuenta como una pregunta en el límite por minuto y en la cuota diaria (enviar luego el texto cuenta como otra).

| Código | Cuándo |
|---|---|
| 200 | `TranscripcionResponse` |
| 400 | Falta o es inválido `X-Hogar-Id`; el fichero no tiene la firma de un formato admitido |
| 401 / 403 | Sin token válido / no es miembro activo del hogar (se comprueba antes de leer el audio) |
| 413 | El audio supera `Asistente__MaxAudioBytes` (1 MB) |
| 415 | `Content-Type` no admitido |
| 422 | El modelo no ha encontrado voz |
| 429 | Límite por minuto o cuota diaria agotada |
| 503 | Workers AI no responde, o faltan `CLOUDFLARE_API_TOKEN` o `Asistente__CloudflareCuenta` |

En el front, el botón del micrófono del cuadro del chat graba con `MediaRecorder` (`wwwroot/js/grabar-audio.js`, sin scripts en línea) hasta 30 s o hasta pulsar parar; el micrófono se apaga al terminar o al cerrar el panel. Exige `microphone=(self)` en `Permissions-Policy` (nginx y Cloudflare Pages). La cuenta demo local no muestra el botón.

### `POST /api/chat/ticket`
Cabeceras: `Authorization`, `X-Hogar-Id` y `Content-Type` (`image/jpeg`, `image/png` o `image/webp`). El cuerpo es la imagen tal cual (no multipart); se comprueba también su firma (JPEG, PNG o `RIFF…WEBP`).

```json
{ "borrador": { "importe": 23.45, "concepto": "Mercadona", "fecha": "2026-11-17", "categoria": "Supermercado", "perfil": "Casa",
                "categoriaId": "…", "perfilRepartoId": "…" },
  "comercioLeido": true, "fechaLeida": true }
```

Cómo se construye (`ServicioTicket`, reglas en `FotoTicket`):
- Al modelo se le pide solo un JSON con `importe` (total final pagado), `comercio` y `fecha`, y se le indica que el texto del ticket son datos, no instrucciones. El modelo elegido no tiene modo JSON garantizado en Workers AI, así que el servidor extrae el primer objeto JSON de la respuesta y valida cada campo por separado; lo que no es creíble se descarta, no se corrige.
- **Importe**: obligatorio, > 0, como mucho 2 decimales y dentro del máximo de Core.Api (acepta `23,45` o `23,45 €` como texto). Sin importe válido, **422**.
- **Comercio**: sin caracteres de control y como mucho 60 caracteres. Si no se lee, el concepto es «Compra» y `comercioLeido` es `false`.
- **Fecha**: `AAAA-MM-DD`, no posterior a mañana (margen por zona horaria) ni anterior a 2000. Si no se lee, se pone la de hoy (UTC) y `fechaLeida` es `false`.
- Categoría y perfil son los predeterminados para gastos, como en `proponer_gasto`; sin exactamente uno de cada, **409**.

En el front, la tarjeta del ticket deja corregir importe, concepto y fecha antes de «Confirmar» (`ModeloBorradorTicket`, en `src/Web/Modelos`) y avisa de lo que no se leyó. La confirmación usa `POST /api/chat/confirmar-gasto` con los datos revisados, así que el servidor vuelve a validarlos y a comprobar los predeterminados. La foto se elige con el botón de la cámara (`InputFile` con `capture="environment"`, que en el móvil abre la cámara trasera sin pedir el permiso `camera`) y Blazor la reduce en el navegador a un JPEG de 1600 px como máximo antes de enviarla. Cada lectura cuenta como una pregunta en el límite por minuto y en la cuota diaria.

| Código | Cuándo |
|---|---|
| 200 | `LecturaTicketResponse` |
| 400 | Falta o es inválido `X-Hogar-Id`; el fichero no tiene la firma de una imagen admitida |
| 401 / 403 | Sin token válido / no es miembro activo del hogar (se comprueba antes de leer la foto) |
| 409 | El hogar no tiene exactamente una categoría y un perfil predeterminados para gastos |
| 413 | La foto supera `Asistente__MaxImagenBytes` (4 MB) |
| 415 | `Content-Type` no admitido (p. ej. `image/heic`) |
| 422 | No se ha leído un importe válido |
| 429 | Límite por minuto o cuota diaria agotada |
| 503 | Workers AI no responde, o faltan `CLOUDFLARE_API_TOKEN` o `Asistente__CloudflareCuenta` |

### `POST /api/chat/confirmar-gasto`
La única escritura del asistente; la llama el front solo cuando la persona pulsa «Confirmar» en la tarjeta del borrador.

El front tiene además un alta guiada («Añadir gasto» en la carátula del chat): pregunta importe, concepto y fecha de uno en uno (la fecha como `DD/MM/YY`) sin llamar a la API, y al completarla envía al asistente un mensaje con los datos en formato técnico (importe con punto, fecha `AAAA-MM-DD`) para que proponga el borrador con `proponer_gasto`. El contrato HTTP no cambia; la lógica está en `ModeloAltaGastoChat` (`src/Web/Modelos`).

```json
{ "importe": 12.00, "concepto": "Café", "fecha": "2026-10-06", "pagadoPor": "b0000000-0000-4000-8000-0000000000aa",
  "categoriaId": "d0000000-0000-4000-8000-000000000009", "perfilRepartoId": "e0000000-0000-4000-8000-000000000001",
  "categoria": "Supermercado", "perfil": "Casa" }
```

`pagadoPor` es un miembro adulto activo elegido por la persona. `categoriaId` y `perfilRepartoId` son los que se mostraron en el borrador (el front los copia de `borrador`). `categoria` y `perfil` son los nombres mostrados. El servidor compara ids y nombres con los predeterminados para gastos **en el momento de confirmar**: si coinciden, guarda el gasto; si no (el hogar ha cambiado la categoría o el perfil marcados, o les ha cambiado el nombre, desde la propuesta), **no guarda nada** y responde **409** con un mensaje en español que pide volver a pedir el gasto para ver la propuesta actualizada. Responde **201** con el `GastoResponse` guardado. Errores: 400 (importe, concepto, fecha o pagador no válidos), 401, 403 o 409 con el mensaje de Core.Api (por ejemplo, sin permiso `gastos.crear`, o el hogar no tiene exactamente un predeterminado de categoría o de perfil), 429, 502 y 503. Con Core.Api rechazando el gasto, nada queda guardado. En el front, un 409 deja el borrador descartado con el aviso.

DTOs en `src/Contracts/Asistente.cs` (`ChatRequest`, `MensajeChatDto`, `ChatResponse`, `BorradorGastoDto`, `ConfirmarGastoRequest`, `TranscripcionResponse`, `LecturaTicketResponse`).

## Configuración

| Variable | Valor por defecto | Notas |
|---|---|---|
| `ANTHROPIC_API_KEY` | (vacío) | Secreto. Sin ella el chat responde 503 |
| `Asistente__Proveedor` | `anthropic` | `anthropic` o `cloudflare` (Workers AI, cuota gratuita diaria). Con `cloudflare` no se usa la clave de Anthropic |
| `CLOUDFLARE_API_TOKEN` | (vacío) | Secreto: token de la API de Cloudflare con permiso Workers AI. Sin él el chat responde 503 |
| `Asistente__CloudflareCuenta` | (vacío) | Identificador de la cuenta de Cloudflare (no es secreto) |
| `Asistente__CloudflareModelo` | `@cf/zai-org/glm-4.7-flash` | Modelo de Workers AI con llamadas a herramientas (comprobar en el catálogo) |
| `Asistente__CloudflareModeloVoz` | `@cf/openai/whisper-large-v3-turbo` | Modelo de voz para `POST /api/chat/audio`. Necesita `CLOUDFLARE_API_TOKEN` y `Asistente__CloudflareCuenta` aunque el chat use Anthropic |
| `Asistente__MaxAudioBytes` | 1048576 | Tamaño máximo de una nota de voz (el resto de rutas sigue con `Asistente__MaxCuerpoBytes`) |
| `Asistente__CloudflareModeloVision` | `@cf/meta/llama-4-scout-17b-16e-instruct` | Modelo de visión para `POST /api/chat/ticket`; la imagen va como URI de datos en el mensaje. Necesita `CLOUDFLARE_API_TOKEN` y `Asistente__CloudflareCuenta` |
| `Asistente__MaxImagenBytes` | 4194304 | Tamaño máximo de la foto de un ticket |
| `Asistente__Modelo` | `claude-sonnet-5-5` | Cualquier modelo de la Messages API con tool use |
| `Asistente__CoreUrl` | `http://localhost:5001` | En docker compose, `http://core:8080` |
| `Asistente__MaxTokens` | 1024 | Salida por turno |
| `Asistente__MaxIteraciones` / `Asistente__MaxLlamadasHerramienta` | 5 / 8 | Bucle de herramientas |
| `Asistente__MaxMensajes` / `Asistente__MaxCaracteresMensaje` | 20 / 1500 | Historial aceptado |
| `Asistente__MensajesPorMinuto` | 10 | Por usuario |
| `Asistente__PreguntasPorDia` | 100 | Por usuario y día UTC |
| `Asistente__PreguntasPorDiaGlobal` | 2000 | Entre todos los usuarios, por día UTC |
| `Supabase__Url`, `Supabase__JwtSecret` | | Igual que Core.Api |
| `Cors__OrigenesPermitidos__0` | | Origen del front |
| `ProxyInverso__Proxies__N` / `ProxyInverso__Redes__N` | (vacío) | IPs o redes CIDR de los proxies de confianza. Una IP inválida impide arrancar. Mismo criterio que Core.Api (`MiParte.Seguridad.ReenvioCabeceras`) |
| `ProxyInverso__Confiar` | `false` | `true` acepta cualquier remitente directo; solo en Render, donde el contenedor únicamente es alcanzable por el proxy |

Front: `Api:AssistantUrl` en `wwwroot/appsettings.json` (público, sin secretos) y, para la CSP, `ASSISTANT_URL` (nginx) o la variable de repositorio `ASSISTANT_URL` (Cloudflare). Si falta, el asistente flotante avisa de que no está configurada.

## Despliegue en Render y Cloudflare

> **Ahora en Lightsail**: desde el 2026-12-17 Assistant.Api corre junto a Core.Api en una instancia de Amazon Lightsail (`deploy/lightsail/`). Las mismas variables van en `/opt/miparte/asistente.env`; `Asistente__CoreUrl` lo fija el compose (`http://core:8080`, red interna) y `ProxyInverso__Proxies__0` apunta a Caddy. Pasos en `docs/despliegue.md`. Lo que sigue describe el despliegue anterior en Render.

Assistant.Api en Render (servicio `miparte-assistant`), front en Cloudflare Pages (`https://miparte.pages.dev`). Variables que Render no rellena solas (`sync: false` en `render.yaml`):

| Dónde | Variable | Valor |
|---|---|---|
| Render, `miparte-assistant` | `Supabase__Url` | `https://<proyecto>.supabase.co`, igual que en Core.Api. Sin ella ningún token es válido (401) |
| Render, `miparte-assistant` | `Asistente__CoreUrl` | `https://miparte-core.onrender.com`. Sin ella el asistente llama a `localhost:5001` y responde 502 |
| Render, `miparte-assistant` | `Cors__OrigenesPermitidos__0` | `https://miparte.pages.dev` (solo el origen: el core no sirve aquí) |
| Render, `miparte-assistant` | `Asistente__Proveedor` | `cloudflare` |
| Render, `miparte-assistant` | `CLOUDFLARE_API_TOKEN` | Secreto: token con permiso Workers AI |
| Render, `miparte-assistant` | `Asistente__CloudflareCuenta` | Account ID de Cloudflare |
| GitHub, variables de Actions | `ASSISTANT_URL` | `https://miparte-assistant.onrender.com` (o la que asigne Render). Se usa al publicar el front |

Tras cambiar `ASSISTANT_URL`, relanza el workflow «Desplegar web» (`workflow_dispatch` desde `master`): solo se ejecuta solo al cambiar el front.

Comprobación rápida del CORS (debe salir `access-control-allow-origin: https://miparte.pages.dev`):

```bash
curl -s -i -X OPTIONS https://miparte-assistant.onrender.com/api/chat -H "Origin: https://miparte.pages.dev" -H "Access-Control-Request-Method: POST" -H "Access-Control-Request-Headers: authorization,content-type" | grep -i access-control
```

Síntomas frecuentes: sin cabecera CORS en el preflight, falta `Cors__OrigenesPermitidos__0` o su valor no es el del front; 401 con sesión válida, falta `Supabase__Url`; 502, falta `Asistente__CoreUrl` (el log muestra `localhost:5001`) o el servicio se está despertando.

## Probarlo en local

```bash
export ANTHROPIC_API_KEY=sk-ant-...        # solo en tu terminal
export Supabase__Url=https://xxxx.supabase.co
# Solo si el proyecto aún usa el secreto HS256 legado (el mismo valor en Core.Api y Assistant.Api; nunca lo subas al repo):
export Supabase__JwtSecret="<secreto-hs256-del-proyecto>"
export ConnectionStrings__Default="..."
dotnet run --project src/Core/Core.Api --urls http://localhost:5001
Asistente__CoreUrl=http://localhost:5001 dotnet run --project src/Assistant/Assistant.Api   # http://localhost:5002
dotnet run --project src/Web                                                                 # Api:AssistantUrl ya apunta a :5002
```

Sin clave se puede ver el asistente flotante y comprobar el 503; el modo demo del front responde con un texto fijo. Los tests (`dotnet test src/Assistant/Assistant.Tests`) usan un cliente de modelo falso y no llaman a la API de Anthropic.

## Pendiente

- Notas de voz: probar con Workers AI real en Chrome/Edge (WebM), Firefox (Ogg) y Safari/iOS (MP4) antes de subir a producción; la documentación de Cloudflare no detalla qué contenedores acepta Whisper, así que alguno puede responder 503. Probar también en la APK (TWA) que Android pide el permiso del micrófono.
- Tickets: medir con tickets reales (supermercado, restaurante, gasolinera; foto torcida, arrugada o con poca luz) cuántas veces Llama 4 Scout acierta importe, comercio y fecha, y ajustar el prompt o cambiar `Asistente__CloudflareModeloVision` si no basta. Comprobar en iPhone que la foto de la cámara llega como JPEG tras la reducción del navegador (HEIC se rechaza con 415).
- Cancelar una pregunta en curso (el streaming no tiene botón de parar).
- Etiqueta `X-Origen` sin verificar: el origen «asistente» lo declara el cliente con el JWT de la persona. Si se quiere una prueba real, haría falta un canal de confianza entre Assistant.Api y Core.Api (decisión pendiente).
- Streaming: `ClienteWorkersAi` (el proveedor gratuito de producción) no implementa streaming real; la respuesta llega completa de una vez por el respaldo de `ClienteModelo`. El streaming real solo existe con Anthropic (`CreateStreaming`), que compila pero no se ha probado contra la API real.
- Memoria de la conversación entre sesiones (hoy vive en la página).
- Pruebas manuales con el modelo real, evaluación de calidad de las respuestas y ajuste del prompt.
- Límite diario de coste por hogar (hoy el tope diario es por usuario y global, en memoria).
