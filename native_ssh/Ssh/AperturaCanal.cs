using Renci.SshNet.Common;
using NativeSsh.Comun;

namespace NativeSsh.Ssh
{
    // La apertura de un canal (exec, sftp o el shell) en la conexión, con unos pocos reintentos si el servidor la rechaza.
    // OpenSSH libera la sesión de un canal cerrado más tarde de lo que el cliente da el canal por cerrado, en dos casos medidos:
    // - recoge los canales muertos después de despachar todos los paquetes de la misma lectura (medido con 10.6p2): si nuestro
    //   CLOSE de un canal que cerró el servidor y la apertura siguiente le llegan juntos (con el servidor cargado o la red
    //   juntando los paquetes), rechaza la apertura por MaxSessions aunque el canal ya esté cerrado. El rechazo lo envía al
    //   despachar esa lectura y recoge los canales antes de leer otra, así que la apertura que sale después de recibir el
    //   rechazo le llega ya con la sesión libre;
    // - la sesión de un subsistema (sftp) la libera cuando termina su proceso, después de cerrarse el canal: con MaxSessions 1,
    //   la apertura del canal exec que comprueba el sha256 de una subida le llegaba antes, y el reintento inmediato también
    //   (del último rechazo a su «Close session», de 0,02 a 0,6 ms, en 50 subidas en cinco distribuciones; 49 fallaban).
    // Por eso el primer reintento va en el acto y los siguientes tras una espera corta y creciente (20, 60 y 180 ms: unas
    // décimas en total). Con un límite real (otros canales abiertos de verdad) se rechazan todos y el error es el de siempre,
    // esas décimas más tarde. El margen medido (cinco distribuciones con MaxSessions 1, 4185 aperturas): sin frenar el
    // servidor, la más tardía entra al tercer intento, 36,5 ms después del primer rechazo; con el sshd frenado (de 0,2 a 0,02
    // CPU), el quinto y último intento se usó en 14 de ellas (hasta el 1 % a 0,02 CPU), entre 261 y 499 ms después del primer
    // rechazo, y ninguna se rechazó del todo. Con un servidor así de lento no queda margen detrás del último intento: un rechazo
    // de más sale como el de un límite real, y repetir la operación la termina.
    // El reintento atiende a la cancelación de quien abre, también el inmediato: cancelada, sale la cancelación (con el
    // rechazo dentro) sin volver a abrir el canal, que si no mandaría la orden aunque nadie esperara ya su resultado. 'abrir'
    // crea y abre un objeto nuevo en cada llamada: el del intento rechazado ya no sirve (SshCommand se queda con su operación
    // a medias) y lo libera quien lo creó.
    internal static class AperturaCanal
    {
        // Solo para pruebas: en lugar de la espera antes de un reintento (con su duración y el token de quien abre). Por flujo
        // (AsyncLocal): no lo ven las demás pruebas.
        internal static readonly AsyncLocal<Action<TimeSpan, CancellationToken>?> EsperaPrueba = new();

        // La espera antes de cada reintento, en milisegundos: el primero, en el acto.
        private static ReadOnlySpan<int> EsperasMs => [0, 20, 60, 180];

        public static T Abrir<T>(Func<T> abrir, CancellationToken cancelacion = default)
        {
            for (int intento = 0; ; intento++)
            {
                try
                {
                    return abrir();
                }
                catch (SshChannelOpenRejectedException ex) when (intento < EsperasMs.Length)
                {
                    // Flujo normal: puede ser el canal que el servidor aún no ha liberado; se intenta otra vez, si quien abre no
                    // se ha cancelado.
                    DepuracionInterna.Escribir($"apertura de canal rechazada (intento {intento + 1}); se reintenta tras {EsperasMs[intento]} ms: {ex.GetType().Name}: {ex.Message}");
                    if (cancelacion.IsCancellationRequested)
                        throw new OperationCanceledException("La apertura del canal se canceló tras un rechazo del servidor.", ex, cancelacion);
                    Esperar(TimeSpan.FromMilliseconds(EsperasMs[intento]), cancelacion);
                }
            }
        }

        private static void Esperar(TimeSpan espera, CancellationToken cancelacion)
        {
            if (espera <= TimeSpan.Zero)
                return;

            // Task.Delay atiende el token sin tocar su WaitHandle, que lanza ObjectDisposedException si quien abre ya liberó la fuente
            // del token, cancelada o no (medido en .NET 10): un canal exec la libera al volver (EjecutarCanalExecAsync, con su
            // 'using') mientras la apertura sigue en segundo plano. Cancelado, lanza la cancelación (TaskCanceledException).
            if (EsperaPrueba.Value is { } prueba)
                prueba(espera, cancelacion);
            else
                Task.Delay(espera, cancelacion).GetAwaiter().GetResult();
        }
    }
}
