using System.Net;
using MiParte.Contracts;
using MiParte.Core.Application.Contacto;
using MiParte.Web.Api;

namespace MiParte.Web.Modelos;

/// <summary>Situación de la denuncia de una respuesta del asistente.</summary>
public enum EstadoDenuncia
{
    /// <summary>Sin denunciar.</summary>
    Ninguna,

    /// <summary>Envío en curso.</summary>
    Enviando,

    /// <summary>Denuncia entregada.</summary>
    Enviada,
}

/// <summary>
/// Denuncia de una respuesta del asistente como ofensiva o inapropiada (Google Play lo exige a las apps con contenido generado por IA).
/// Se envía al buzón de contacto (<c>POST /api/contacto</c>, motivo <see cref="ServicioContacto.MotivoDenunciaIa"/>) con la pregunta y la
/// respuesta, porque la conversación no se guarda en el servidor. No depende de Blazor.
/// </summary>
/// <param name="api">Cliente de Core.Api.</param>
/// <param name="email">Correo de la sesión, para poder contestar; el contacto lo exige.</param>
public sealed class ModeloDenunciaRespuesta(CoreApiClient api, string? email)
{
    /// <summary>Situación del envío.</summary>
    public EstadoDenuncia Estado { get; private set; } = EstadoDenuncia.Ninguna;

    /// <summary>Error que mostrar; null si no hay.</summary>
    public string? Error { get; private set; }

    /// <summary>Envía la denuncia una sola vez. Ante un fallo deja el error y permite reintentar.</summary>
    /// <param name="pregunta">Pregunta de la persona que originó la respuesta; puede faltar.</param>
    /// <param name="respuesta">Texto de la respuesta denunciada.</param>
    public async Task DenunciarAsync(string? pregunta, string respuesta)
    {
        if (Estado != EstadoDenuncia.Ninguna) return;
        if (string.IsNullOrWhiteSpace(email))
        {
            Error = "No sabemos a qué correo contestarte. Escríbenos desde la página de contacto.";
            return;
        }

        Estado = EstadoDenuncia.Enviando;
        Error = null;
        try
        {
            await api.EnviarContactoAsync(new ContactoRequest(ServicioContacto.MotivoDenunciaIa, email.Trim(), Mensaje(pregunta, respuesta)));
            Estado = EstadoDenuncia.Enviada;
        }
        catch (ApiException e)
        {
            Estado = EstadoDenuncia.Ninguna;
            Error = e.Codigo switch
            {
                HttpStatusCode.TooManyRequests => "Has enviado varios avisos seguidos. Espera un rato y vuelve a probar.",
                HttpStatusCode.Conflict => e.Message, // modo demo
                _ => "No se ha podido enviar el aviso ahora mismo. Puedes escribirnos desde la página de contacto.",
            };
        }
    }

    /// <summary>
    /// Cuerpo del aviso: pregunta y respuesta recortadas para que el total quepa en <see cref="ServicioContacto.MaxLongitudMensaje"/>
    /// (la respuesta tiene prioridad, que es lo denunciado).
    /// </summary>
    /// <param name="pregunta">Pregunta que originó la respuesta, si se conoce.</param>
    /// <param name="respuesta">Respuesta denunciada.</param>
    public static string Mensaje(string? pregunta, string respuesta)
    {
        const string Cabecera = "Respuesta del asistente denunciada como ofensiva o inapropiada desde el chat.\n\n";
        var resto = ServicioContacto.MaxLongitudMensaje - Cabecera.Length - "Pregunta:\n\n\nRespuesta:\n".Length;
        var r = Recortar(respuesta.Trim(), resto * 3 / 4);
        var p = Recortar(pregunta?.Trim() is { Length: > 0 } q ? q : "(no disponible)", resto - r.Length);
        return $"{Cabecera}Pregunta:\n{p}\n\nRespuesta:\n{r}";
    }

    private static string Recortar(string texto, int max) => texto.Length <= max ? texto : texto[..(max - 1)] + "…";
}
