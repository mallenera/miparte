# Despliegue

Front en Cloudflare Pages (gratis), Core.Api y Assistant.Api en una instancia de Amazon Lightsail de 7 $ al mes (precio fijo) y datos/Auth en Supabase (gratis). Antes las APIs estaban en Render; sus secciones se conservan más abajo como referencia.

| Pieza | Dónde | Cómo se publica |
|---|---|---|
| Front (`src/Web`) | Cloudflare Pages, proyecto `miparte` | `.github/workflows/deploy-web.yml` en cada push a `master` que toque el front |
| Core.Api y Assistant.Api | Amazon Lightsail, instancia Ubuntu con Docker Compose y Caddy (`deploy/lightsail/`) | `.github/workflows/deploy-lightsail.yml` cuando CI pasa en `master` |
| Esquema | Supabase | `src/Database/MiParte.Database` (`migrar`) sobre la base del proyecto, **antes** de desplegar el código que la usa. Ver `pendientes` para comprobar qué falta |

## Esquema en Supabase

El esquema se aplica con el proyecto `MiParte.Database`, no con la CLI de Supabase. Con la cadena del Session pooler (puerto 5432) en una variable de entorno, sin escribirla en ningún fichero del repo:

```bash
dotnet run --project src/Database/MiParte.Database -- pendientes --conexion "$DATABASE_URL"
```

```bash
dotnet run --project src/Database/MiParte.Database -- migrar --conexion "$DATABASE_URL"
```

`pendientes` lista lo que falta sin tocar la base; `migrar` lo aplica y es idempotente. Detalle en `src/Database/MiParte.Database/Estructura/README.md`.

`migrar` se ejecuta con el usuario `postgres` (propietario del esquema). Core.Api **no**: usa el rol `miparte_api`.

### Rol de la base de datos para Core.Api (`miparte_api`)

`postgres` es propietario de las tablas: se salta la RLS y puede crear o borrar tablas, leer `auth.users` o vaciar la auditoría. Si la API se conectara con él, un fallo en la API o una cadena de conexión filtrada darían control total de la base. `migrar` (script `Scripts/Antes/20261027140000_rol_miparte_api.sql` y `Estructura/05_Seguridad`) crea el rol `miparte_api`, que solo puede:

- leer, insertar, actualizar y borrar filas de las tablas de `public` (en `auditoria`, solo leer e insertar), con una política RLS propia (`api_servicio`) que le deja ver todas las filas: el aislamiento por hogar dentro de la API lo sigue haciendo el filtro global de `MiParteDbContext`;
- nada más: ni DDL, ni `TRUNCATE`, ni el esquema `auth`, ni el journal de migraciones, ni las RPC `crear_hogar`/`aceptar_invitacion`, ni hacerse pasar por otro rol.

`EsquemaPostgresTests.RolDeLaApi_SoloLeeYEscribeFilasDePublic` lo comprueba, y en CI todas las pruebas de API contra PostgreSQL arrancan Core.Api con este rol (`MIPARTE_TEST_DB_API`).

El rol se crea **sin contraseña** (nunca va en el repositorio). Una vez, tras `migrar`:

1. Genera una contraseña larga sin `;` ni `=` (p. ej. `openssl rand -hex 32`; en Windows, `openssl` viene con Git: `& "C:\Program Files\Git\usr\bin\openssl.exe" rand -hex 32`).
2. Supabase → SQL Editor: `alter role miparte_api with password '<contraseña>';`
3. En el servidor de Lightsail (`ssh -i ~/.ssh/miparte-despliegue despliegue@<IP>`), edita `/opt/miparte/core.env`: en `ConnectionStrings__Default`, la misma cadena del Session pooler cambiando el usuario a `miparte_api.<project-ref>` (el sufijo es el mismo que en `postgres.<project-ref>`; no `miparte.postgres.<ref>`, que el pooler no reconoce) y la contraseña nueva. Haz antes una copia (`cp core.env core.env.antes`) y después `cd /opt/miparte && docker compose up -d core`.
4. Comprueba que `https://<DOMINIO_CORE>/health/listo` responde `ok`, que la web carga los datos del hogar y que `docker compose logs --tail 100 core` no muestra `permission denied` ni `password authentication failed`. Si falla, vuelve a la copia mientras lo revisas. El aviso `libgssapi_krb5.so.2: cannot open shared object file` del log es inofensivo (Npgsql prueba Kerberos al conectar).
5. Cuando funcione, **cambia la contraseña de `postgres`** (Supabase → Database → Settings → Database password → *Reset database password*): ha estado en servicios desplegados y ya no debe estar en ninguno. Guárdala solo donde ejecutes `migrar` (el `.env` local) y borra del servidor la copia del paso 3, que la contiene.

Según la documentación de Supabase, los roles propios con `LOGIN` funcionan en conexión directa y en los poolers sin registrarlos aparte. Si acabas de cambiar una contraseña, el Session pooler puede tardar unos minutos en aceptarla (`28P01`) y, al cambiar la de `postgres`, Core.Api puede fallar una comprobación de `/health/listo` mientras el pooler renueva sus conexiones. La conexión directa (`db.<project-ref>.supabase.co`) solo tiene IPv6; desde una red sin IPv6 no sirve para descartar el retraso del pooler.

Para cambiar la contraseña de `miparte_api` más adelante, repite los pasos 1-4. Una tabla nueva hereda los permisos de `miparte_api` (permisos por defecto de `00_Esquema.sql`), pero necesita también su política `api_servicio` en `05_Seguridad`; el test anterior falla si falta.

## Core.Api y Assistant.Api en Lightsail

Una instancia Linux de Lightsail de 7 $ al mes (~1 GB de RAM, IPv4 incluida) ejecuta `deploy/lightsail/docker-compose.yml`: Core.Api, Assistant.Api y Caddy, que obtiene los certificados de Let's Encrypt y es lo único expuesto (puertos 80 y 443). El precio es fijo con independencia del número de servicios; solo se cobraría aparte el tráfico por encima del incluido en el plan. Las imágenes se construyen en GitHub Actions y se suben al servidor por SSH (`docker save | docker load`), sin registro de imágenes.

| Fichero | Qué es |
|---|---|
| `deploy/lightsail/docker-compose.yml` | Las tres piezas. Las APIs corren sin privilegios, con sistema de ficheros de solo lectura, límite de memoria y sin puertos publicados; solo Caddy (IP fija `172.30.0.10`) puede reenviar `X-Forwarded-For` (`ProxyInverso__Proxies__0`) |
| `deploy/lightsail/Caddyfile` | HTTPS y proxy inverso por nombre de host; añade HSTS y no guarda registro de accesos |
| `deploy/lightsail/preparar-servidor.sh` | Preparación única del servidor: Docker, actualizaciones de seguridad automáticas con reinicio a las 04:30, 1 GB de swap, SSH solo con clave, fail2ban y usuario `despliegue` |
| `deploy/lightsail/*.env.ejemplo` | Plantillas de los ficheros del servidor (los reales nunca van al repo) |
| `.github/workflows/deploy-lightsail.yml` | Construye, sube, arranca y comprueba `/health/listo` y `/health` |

En el servidor, `/opt/miparte` contiene, además de lo que copia el workflow: `.env` (dominios de Caddy e `IMAGEN_TAG`, que escribe el workflow), `core.env` y `asistente.env` (variables de cada API, como las que tenían en Render; la cadena de la base de datos solo en `core.env`) y `secretos/supabase-ca.crt` (certificado de Supabase para `VerifyFull`, montado en la misma ruta que en Render, `/etc/secrets/supabase-ca.crt`).

### Puesta en marcha (una vez)

1. **Proyecto de AWS** (nueva experiencia, plan gratuito con 100 $ de crédito; Lightsail está incluido): revisa el límite de gasto en AWS Settings → Billing y crea un presupuesto (Billing and Cost Management → Budgets) de 10 $ con aviso por correo. El plan gratuito obliga a pasar al de pago al agotar el crédito o a los 6 meses.
2. **Instancia**: Lightsail → Create instance → región del proyecto de AWS, **eu-north-1** (Estocolmo; la nueva experiencia de AWS solo deja crear recursos en la región del proyecto, aunque Supabase esté en otra) → Linux/Unix, *OS Only*, **Ubuntu 24.04 LTS** → plan de **7 $** con IPv4 → nombre `miparte`.
3. **Red**: pestaña *Networking* → *Attach static IP* (gratis mientras esté asociada; sin ella la IP cambia al parar la instancia). En el firewall IPv4 deja SSH (22), HTTP (80) y HTTPS (443). SSH queda abierto porque GitHub Actions no tiene IPs fijas; solo admite clave y fail2ban corta los intentos.
4. **Clave de despliegue** en tu equipo (sin frase de paso, porque la usa GitHub Actions; pulsa Intro dos veces):

   ```powershell
   ssh-keygen -t ed25519 -f $HOME\.ssh\miparte-despliegue -C despliegue-github
   ```

5. **Preparar el servidor**: en Lightsail, *Connect using SSH* (consola en el navegador) y:

   ```bash
   curl -fsSL https://raw.githubusercontent.com/mallenera/miparte/master/deploy/lightsail/preparar-servidor.sh -o preparar.sh
   sudo bash preparar.sh "<contenido de miparte-despliegue.pub>"
   ```

6. **Ficheros del servidor**, en la misma consola (copia los valores de Render → Environment de cada servicio; las plantillas están en `deploy/lightsail/`):

   ```bash
   sudo -u despliegue nano /opt/miparte/.env            # DOMINIO_CORE y DOMINIO_ASISTENTE
   sudo -u despliegue nano /opt/miparte/core.env
   sudo -u despliegue nano /opt/miparte/asistente.env
   sudo -u despliegue nano /opt/miparte/secretos/supabase-ca.crt   # contenido del certificado de Supabase
   sudo chmod 600 /opt/miparte/.env /opt/miparte/core.env /opt/miparte/asistente.env
   sudo chmod 644 /opt/miparte/secretos/supabase-ca.crt   # lo lee el usuario sin privilegios del contenedor
   ```

   Sin dominio propio, los dominios son `core.<IP con guiones>.sslip.io` y `asistente.<IP con guiones>.sslip.io` (sslip.io resuelve ese nombre a la IP). Con dominio propio, crea dos registros A hacia la IP estática y usa esos nombres.
7. **GitHub** → Settings → Secrets and variables → Actions:
   - Secretos: `LIGHTSAIL_HOST` (IP estática), `LIGHTSAIL_SSH_KEY` (contenido de `miparte-despliegue`, la clave **privada**) y `LIGHTSAIL_KNOWN_HOSTS` (salida de `ssh-keyscan <IP>` desde tu equipo).
   - Variables: `CORE_URL` = `https://<DOMINIO_CORE>` y `ASSISTANT_URL` = `https://<DOMINIO_ASISTENTE>`.
8. **Primer despliegue**: Actions → «Desplegar API en Lightsail» → *Run workflow* (rama `master`). Después se lanza solo cada vez que CI pasa en `master`.
9. **Front**: Actions → «Desplegar web» → *Run workflow*, para que `Api:CoreUrl`, `Api:AssistantUrl` y la CSP usen las URLs nuevas.
10. **Comprobar**: `https://<DOMINIO_CORE>/health/listo` responde `ok`, la web carga los datos del hogar y el chat contesta. La vigilancia (alarma de Lightsail y «Vigilar salud») está en [Disponibilidad y estadísticas](#disponibilidad-y-estadísticas).

### Operación

- Estado y logs: *Connect using SSH* y `cd /opt/miparte && sudo -u despliegue docker compose ps` (o `... logs --tail 100 core`). Los errores 500 dejan su traza aquí, como antes en los logs de Render.
- Cambiar una variable: edita `core.env` o `asistente.env` y `sudo -u despliegue docker compose up -d` (recrea solo lo que cambia). Las secciones de `VerifyFull`, claves VAPID y Resend de más abajo siguen valiendo: donde dicen «Render → Environment», aquí es `core.env`, y el certificado ya está en `secretos/supabase-ca.crt`, montado en `/etc/secrets/supabase-ca.crt`.
- Volver a una versión anterior: relanza «Desplegar API en Lightsail» desde la ejecución de ese commit (*Re-run jobs*).
- Copias: Lightsail → *Snapshots* → activa las instantáneas automáticas diarias (se cobran aparte, céntimos por GB). El servidor no guarda datos propios: todo está en Supabase y en este repositorio, salvo los ficheros de `/opt/miparte`, que conviene guardar también fuera.

## Core.Api en Render (anterior)

1. Render → New → Blueprint, conecta el repositorio y elige `render.yaml`.
2. Rellena las tres variables que pide:
   - `Supabase__Url`: `https://<project-ref>.supabase.co`.
   - `ConnectionStrings__Default`: Session pooler de Supabase (puerto 5432, no el 6543), ver `.env.example`. Usa el host exacto de Connect → Session pooler (los proyectos nuevos son `aws-1-...`; un host inexistente da `Name or service not known` en el log).
   - `Cors__OrigenesPermitidos__0`: `https://miparte.pages.dev` (solo el origen).
3. Cuando termine, `https://miparte-core.onrender.com/health` debe responder. Esa URL (la real que asigne Render) es la variable `CORE_URL` de GitHub Actions para el front.

`miparte-core` va en el plan de 7 $ (**0.5c-512mb**, antes «Starter»; `plan: 0.5c-512mb` en `render.yaml`, de pago y con método de pago en la cuenta de Render): no se duerme y no sufre arranques en frío. En el plan gratuito el servicio se duerme tras 15 minutos sin tráfico y la primera petición tarda 30-60 s en despertarlo; es lo que sigue pasando con `miparte-assistant`.

### Conexión TLS con verificación (`VerifyFull`)

`SSL Mode=Require` cifra pero no comprueba quién responde. Para validar el certificado del servidor:

1. Supabase → Project Settings → Database → **SSL Configuration** → *Download certificate* (fichero `.crt`; es público, no un secreto).
2. Render → `miparte-core` → Environment → **Secret Files** → *Add Secret File*: nombre `supabase-ca.crt`, contenido el del certificado. Queda en `/etc/secrets/supabase-ca.crt`.
3. Cambia `ConnectionStrings__Default` a `...;SSL Mode=VerifyFull;Root Certificate=/etc/secrets/supabase-ca.crt` (en lugar de `SSL Mode=Require`) y guarda; Render redespliega.
4. Si el log muestra un error de certificado o de nombre, no bajes a `Require`: corrige el certificado, la ruta de `Root Certificate` o el host (debe ser el del certificado). `VerifyFull` valida cadena y nombre del host; `VerifyCA` solo la cadena.

### Avisos del navegador (claves VAPID)

Los avisos push necesitan un par de claves VAPID en Core.Api. Se generan una sola vez, fuera del repo (con Node instalado: `npx web-push generate-vapid-keys`), y la privada no se guarda en ningún fichero del proyecto:

1. Render → `miparte-core` → Environment: `Notificaciones__VapidPublica` (clave pública), `Notificaciones__VapidPrivada` (clave privada, secreta) y `Notificaciones__Contacto` (`mailto:` de contacto). Render redespliega.
2. Comprueba `GET /api/notificaciones/clave-publica` con un token válido: 200 con la clave pública. Sin claves responde 404 y el front no ofrece los avisos.
3. Si cambias las claves, las suscripciones de los dispositivos dejan de funcionar: cada miembro tiene que volver a activar los avisos.

### Formulario de contacto (Resend)

`POST /api/contacto` envía el mensaje por la API HTTP de Resend. No usa SMTP porque el plan gratuito de Render bloqueaba los puertos SMTP de salida (25, 465 y 587) y Lightsail bloquea por defecto el 25. Sin configuración el endpoint responde 503 y la página de contacto ofrece escribir directamente por correo.

1. Crea una cuenta en Resend con el correo que debe recibir los mensajes (`mipartetuparte@gmail.com`) y genera una API key con permiso de envío. Es un secreto: no se guarda en ningún fichero del proyecto.
2. Render → `miparte-core` → Environment: `Correo__ResendApiKey` (la clave), `Correo__Destino` (`mipartetuparte@gmail.com`) y, opcionalmente, `Correo__Remitente`. Render redespliega.
3. Sin dominio propio, el remitente por defecto es `Mi parte, tu parte <onboarding@resend.dev>`. Con ese remitente Resend solo entrega al correo de la propia cuenta, que aquí es justo el destino. Si el destino es otro buzón, verifica un dominio en Resend y cambia `Correo__Remitente` a una dirección de ese dominio.
4. Prueba: envía un mensaje desde `/contacto`. Si la página dice que no se ha podido enviar, el log de Render muestra «Resend rechazó el correo de contacto: <código>» (403: remitente o destino no permitidos; 401: clave incorrecta).

Límite: 5 mensajes por hora y usuario o IP (`Limites__ContactoPorHora`).

## Assistant.Api en Render (anterior)

El mismo Blueprint crea `miparte-assistant` (`src/Assistant/Dockerfile`). Pide `Supabase__Url`, `Asistente__CoreUrl` (URL de `miparte-core`, sin barra final), `ANTHROPIC_API_KEY` y `Cors__OrigenesPermitidos__0`; `Supabase__JwtSecret` solo si el proyecto aún usa el secreto HS256 legado. No necesita cadena de conexión. Sin `ANTHROPIC_API_KEY` el chat responde 503. La URL resultante es la variable `ASSISTANT_URL` de GitHub Actions (opcional: sin ella el chat queda desactivado en el front publicado).

## Errores 500

Core.Api responde `500 { "error": "Error interno del servidor." }` ante una excepción no controlada, con las cabeceras CORS ya aplicadas, y deja la traza en el log del contenedor (`cd /opt/miparte && docker compose logs --tail 100 core` en el servidor de Lightsail). Si el navegador muestra un 500, el motivo real está ahí, no en la consola del navegador.

## Front en Cloudflare Pages

Secretos de GitHub `CLOUDFLARE_API_TOKEN` y `CLOUDFLARE_ACCOUNT_ID`, y variable `CORE_URL` con la URL de Core.Api (y opcionalmente `ASSISTANT_URL`, ver arriba). El workflow la usa para `Api:CoreUrl` y para la CSP (`src/Web/cloudflare/_headers.template`, equivalente de `default.conf.template`). Escribe `Api:CoreUrl` y `Api:AssistantUrl` en `appsettings.json` **antes** de `dotnet publish`: el service worker precarga ese fichero comprobando el hash del manifiesto, así que no se puede modificar tras publicar. Antes de subir, `tests/pwa/probar.mjs` prueba la salida publicada con Chromium sobre un servidor que imita a Pages (redirección 308 de `/index.html`, fallback de SPA y `_headers`): primera y segunda visita, ruta profunda, sin conexión, aplicar una versión nueva con «Actualizar» y sin violaciones de CSP. Si falla, no se despliega. El mismo job (`pwa`) corre en cada PR desde `ci.yml`. En local, una vez: `npm ci --prefix tests/pwa` y `npx --prefix tests/pwa playwright install chromium`; después, `node tests/pwa/probar.mjs <salida>/wwwroot` (con `_headers` en la salida si se quiere comprobar la CSP).

**Buscadores** (una vez): dar de alta `https://miparte.pages.dev/` en Google Search Console y en Bing Webmaster Tools (verificación por fichero HTML en `wwwroot` o por etiqueta `meta` en `index.html`) y enviar `https://miparte.pages.dev/sitemap.xml`. Qué ve un buscador y por qué está en `index.html`: ver la fila «Posicionamiento en buscadores» de [README.md](README.md).

## APK de Android (Trusted Web Activity)

La app de Android no es una app nativa: `android/` es un proyecto mínimo generado con [Bubblewrap](https://github.com/GoogleChromeLabs/bubblewrap) que abre `https://miparte.pages.dev` a pantalla completa con Chrome (Trusted Web Activity). Usa la misma PWA, la misma sesión, el mismo service worker y los mismos avisos push, y se actualiza con cada despliegue de la web: solo hay que sacar una APK nueva si cambian el nombre, el icono, los colores de arranque o el dominio.

- **Compilar y firmar**: `./scripts/compilar-apk.ps1` (Windows; usa el JDK y el SDK de Android que instala Visual Studio con la carga de trabajo de MAUI, o los de `JAVA_HOME`/`ANDROID_HOME`). Deja la APK en `android/salida/miparte.apk`. La primera vez crea `android/miparte.keystore` y pide su contraseña; `-Depuracion` compila sin clave propia para una prueba rápida. `-Bundle` genera en su lugar `android/salida/miparte.aab` (Android App Bundle firmado con jarsigner), el formato que exige Google Play.
- **Clave de firma**: `android/miparte.keystore` está en `.gitignore`. Guarda una copia y su contraseña fuera del equipo: sin ellas no se puede actualizar la app ya instalada, habría que desinstalarla y publicar otra.
- **Verificación del dominio**: Android solo quita la barra de direcciones si `https://miparte.pages.dev/.well-known/assetlinks.json` declara el paquete `dev.pages.miparte.twa` y la huella SHA-256 de la clave. El script escribe la huella en `src/Web/wwwroot/.well-known/assetlinks.json`; hay que subir ese cambio a `master` y esperar al despliegue antes de probar la APK. `tests/pwa/probar.mjs` comprueba que el fichero se sirve como JSON, y el service worker no lo precarga. Google Play vuelve a firmar la app con su propia clave (Play App Signing): tras subir el primer AAB, copia la huella SHA-256 de Play Console → *Integridad de la app* → *Firma de apps* y añádela a la lista de `assetlinks.json` (el script conserva las que haya).
- **Cambiar la configuración**: edita `android/twa-manifest.json` y regenera con `npx @bubblewrap/cli update` desde `android/` (necesita `~/.bubblewrap/config.json` con `jdkPath` y `androidSdkPath`). La regeneración reescribe `app/build.gradle`: hay que volver a poner `buildToolsVersion "36.0.0"` y `versionName`, y subir `appVersionCode` en cada APK que se distribuya. `bubblewrap build` no acepta el SDK de Visual Studio; por eso se compila con Gradle desde el script.
- **Publicar en Google Play**: sube `appVersionCode` (y `versionName`) en `twa-manifest.json` y `app/build.gradle`, genera el AAB con `-Bundle` y súbelo a una pista de prueba en Play Console. La ficha necesita: política de privacidad `https://miparte.pages.dev/privacidad` (página estática `wwwroot/privacidad.html`), enlace de borrado de cuenta `https://miparte.pages.dev/eliminar-cuenta` (`DELETE /api/cuenta`), cuestionario de *Seguridad de los datos* coherente con la política (correo, datos financieros que introduce la persona, mensajes al asistente, analítica con consentimiento; cifrado en tránsito; borrado disponible), y una cuenta de prueba con un hogar para la revisión, porque la app no se usa sin sesión. Las respuestas del asistente se pueden denunciar desde el chat (política de contenido generado por IA). Si cambias qué datos se tratan o con qué proveedor, actualiza a la vez `privacidad.html` y la ficha de Play.
- **Requisitos en el móvil**: Android 7 o superior con Chrome; sin un navegador compatible, la app se abre como pestaña con barra de direcciones.

## Disponibilidad y estadísticas

### Caídas (alarma de Lightsail y «Vigilar salud»)

Dos avisos por correo que se complementan (UptimeRobot se retiró: en Lightsail ninguna API se duerme, así que ya no hacía falta para mantenerlas despiertas):

| Aviso | Qué detecta | Dónde se configura |
|---|---|---|
| Alarma `miparte-instancia-caida` | La instancia no supera la comprobación de estado de AWS durante 10 minutos (máquina parada o colgada). Avisa al saltar y al volver a la normalidad | Lightsail → `miparte` → *Metrics* → *Status check failed*; el correo es el método de contacto de la región (hay que verificarlo la primera vez) |
| Workflow «Vigilar salud» (`.github/workflows/vigilar-salud.yml`) | Cada 30 minutos: la web no carga, Core.Api caída **o** sin base de datos (`/health/listo` da 503) o Assistant.Api caída | GitHub Actions; usa las variables `CORE_URL` y `ASSISTANT_URL`. Si falla, GitHub manda el correo a quien cambió por última vez el cron del fichero |

La alarma no ve la aplicación (una API caída con la máquina viva) y el workflow no avisa al instante: GitHub puede retrasar varios minutos las ejecuciones programadas y las **desactiva tras 60 días sin actividad en el repositorio** (Actions → «Vigilar salud» → *Enable workflow* para reactivarlas). Para lanzar una comprobación a mano: *Run workflow*. El historial de ejecuciones hace de registro de disponibilidad; no hay página de estado pública.

### Tiempos dentro de la API (logs del contenedor)

Core.Api y Assistant.Api escriben una línea por petición (categoría `MiParte.Peticiones`; `/health` no se registra):

```text
Petición GET /api/gastos -> 200 en 84 ms
Servicio listo 2310 ms después de arrancar el proceso
```

Solo método, plantilla de ruta (sin ids), código y milisegundos: nada del usuario. Desde `Registro__PeticionLentaMs` (por defecto
1000) la línea sale como aviso (`warn`), así que `docker compose logs core | grep warn` en el servidor lista las peticiones lentas. Cada «Servicio
listo» es un arranque del contenedor (un despliegue, un reinicio o el reinicio automático del servidor tras actualizaciones). Para silenciarlo:
`Logging__LogLevel__MiParte.Peticiones=Warning` deja solo las lentas.

### Usuarios y uso (SQL Editor de Supabase)

Las altas salen de Supabase Auth, que es la fuente fiable. Guarda estas consultas en el SQL Editor; solo devuelven recuentos:

```sql
-- Altas por semana, confirmadas y activas (han entrado en los últimos 30 días)
select date_trunc('week', created_at)::date as semana, count(*) as altas,
       count(*) filter (where email_confirmed_at is not null) as confirmadas,
       count(*) filter (where last_sign_in_at > now() - interval '30 days') as activas_30d
from auth.users group by 1 order by 1;

-- Hogares creados por semana
select date_trunc('week', creado_en)::date as semana, count(*) as hogares from public.hogar group by 1 order by 1;

-- Gastos por mes del gasto (gasto no guarda cuándo se registró, solo su fecha)
select date_trunc('month', fecha)::date as mes, count(*) as gastos, count(distinct hogar_id) as hogares
from public.gasto group by 1 order by 1;
```

## Supabase Auth

Site URL `https://miparte.pages.dev` y Redirect URLs `https://miparte.pages.dev/**` (el botón de Google vuelve a `/login`).
