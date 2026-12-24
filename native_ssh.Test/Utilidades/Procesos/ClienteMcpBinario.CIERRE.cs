using System.Diagnostics;
using System.Runtime.Versioning;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // El cierre medido: cerrar stdin (o mandar SIGTERM) y esperar a que el binario salga como mucho 'plazo', sin leer stdout,
    // para las pruebas que miden si termina y cuánto tarda con lo que haya pendiente. Si no sale en ese plazo, se mata (es el
    // hijo de esta instancia, con su pid guardado al lanzarlo) y se dice; si sale, se exige el código 0, como TerminarAsync.
    public sealed partial class ClienteMcpBinario
    {
        // Cierra stdin y espera la salida. Devuelve si salió dentro del plazo, cuánto tardó desde el cierre y su stderr.
        public async Task<(bool IsSalio, TimeSpan Tardo, string Errores)> CerrarEntradaYEsperarAsync(TimeSpan plazo)
        {
            _isTerminado = true;
            Stopwatch reloj = Stopwatch.StartNew();
            _proceso.StandardInput.Close();
            return await EsperarSalidaAsync(reloj, plazo, "al cerrar stdin");
        }

        // Manda SIGTERM al binario (con stdin abierto) y espera la salida, como CerrarEntradaYEsperarAsync.
        [SupportedOSPlatform("linux")]
        public async Task<(bool IsSalio, TimeSpan Tardo, string Errores)> PararConSigtermYEsperarAsync(TimeSpan plazo)
        {
            _isTerminado = true;
            Stopwatch reloj = Stopwatch.StartNew();
            ServidorHttpBinario.MandarSigterm(_proceso.Id);
            return await EsperarSalidaAsync(reloj, plazo, "al pararlo con SIGTERM");
        }

        // Lo que quedó en stdout sin leer, hasta que se cierra (con el binario ya terminado).
        public Task<string> LeerRestoDeStdoutAsync() => _proceso.StandardOutput.ReadToEndAsync();

        private async Task<(bool IsSalio, TimeSpan Tardo, string Errores)> EsperarSalidaAsync(Stopwatch reloj, TimeSpan plazo, string cuando)
        {
            using CancellationTokenSource limite = new(plazo);
            try
            {
                await _proceso.WaitForExitAsync(limite.Token);
            }
            catch (OperationCanceledException ex)
            {
                // No salió: se mata para no dejarlo vivo; la prueba dice cuánto esperó.
                NativeSsh.Comun.DepuracionInterna.Escribir($"el binario {_proceso.Id} no salió en {plazo.TotalSeconds:0} s {cuando}: {ex.Message}");
                _proceso.Kill(entireProcessTree: true);
                await _proceso.WaitForExitAsync();
                return (false, reloj.Elapsed, await ErroresAsync());
            }

            TimeSpan tardo = reloj.Elapsed;
            string errores = await ErroresAsync();
            ExigirSalidaLimpia(_proceso, cuando, errores);
            return (true, tardo, errores);
        }
    }
}
