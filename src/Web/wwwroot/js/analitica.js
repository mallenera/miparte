// Google Analytics 4, solo con consentimiento: las cookies _ga no son técnicas, así que gtag no se carga hasta que
// la persona acepta en el aviso de index.html (#aviso-cookies). Va en un fichero porque la CSP no permite scripts en
// línea; los orígenes de Google están en script-src, connect-src e img-src de las dos plantillas de cabeceras.
// GA4 cuenta solo las navegaciones de Blazor (medición mejorada, «cambios de página basados en el historial»).
window.miparteAnalitica = (function () {
    // ID de medición de la propiedad de GA4 (G-…). Vacío = analítica desactivada y sin aviso.
    var ID = 'G-V7571V9918';
    var CLAVE = 'miparte.analitica';
    var cargada = false;

    function leer() { try { return localStorage.getItem(CLAVE); } catch (e) { return null; } }
    function guardar(v) { try { localStorage.setItem(CLAVE, v); } catch (e) { } }

    function cargar() {
        if (cargada || !ID) return;
        cargada = true;
        window.dataLayer = window.dataLayer || [];
        window.gtag = function () { window.dataLayer.push(arguments); };
        window.gtag('js', new Date());
        window.gtag('config', ID);
        var s = document.createElement('script');
        s.async = true;
        s.src = 'https://www.googletagmanager.com/gtag/js?id=' + encodeURIComponent(ID);
        document.head.appendChild(s);
    }

    function aviso() { return document.getElementById('aviso-cookies'); }

    function mostrarAviso() {
        var a = aviso();
        if (a && ID) a.hidden = false;
    }

    function elegir(acepta) {
        guardar(acepta ? 'si' : 'no');
        var a = aviso();
        if (a) a.hidden = true;
        if (acepta) cargar();
        // Retirar el consentimiento con gtag ya cargado: se recarga para que deje de medir (y se borran sus cookies).
        else if (cargada) {
            document.cookie.split(';').forEach(function (c) {
                var nombre = c.split('=')[0].trim();
                if (nombre.indexOf('_ga') === 0) document.cookie = nombre + '=; Max-Age=0; path=/; domain=' + location.hostname.replace(/^www\./, '.');
                if (nombre.indexOf('_ga') === 0) document.cookie = nombre + '=; Max-Age=0; path=/';
            });
            location.reload();
        }
    }

    function iniciar() {
        if (!ID) return;
        var a = aviso();
        if (a) {
            a.querySelector('[data-cookies="si"]').addEventListener('click', function () { elegir(true); });
            a.querySelector('[data-cookies="no"]').addEventListener('click', function () { elegir(false); });
        }
        var v = leer();
        if (v === 'si') cargar();
        else if (v !== 'no') mostrarAviso();
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', iniciar);
    else iniciar();

    // mostrarAviso permite cambiar la elección más tarde (p. ej. desde un enlace «Cookies»).
    return { mostrarAviso: mostrarAviso };
})();
