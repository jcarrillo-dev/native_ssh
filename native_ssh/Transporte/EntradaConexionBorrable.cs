using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using NativeSsh.Comun;

namespace NativeSsh.Transporte
{
    // La entrada de cada conexión HTTP (lo que Kestrel lee del socket), puesta a cero en cuanto Kestrel la consume, y lo que
    // quede sin consumir, al cerrarse la conexión. FiltroEntradaHttp pone a cero los bloques del cuerpo que le da el
    // BodyReader, pero por debajo quedaban los bytes crudos de la conexión, que Kestrel devuelve a su pool sin borrar:
    // con Transfer-Encoding: chunked (Kestrel decodifica el cuerpo a un pipe propio y los trozos crudos se quedaban) y con
    // un Content-Length menor que el cuerpo (lo que sobra lo toma por otra petición, la rechaza y cierra), con el secreto de
    // un ssh_input dentro (medido: 1 copia en reposo).
    // Se pone a cero exactamente lo consumido (AdvanceTo), que Kestrel ya no vuelve a mirar: las cabeceras ya están copiadas
    // y el cuerpo con Content-Length se lo ha llevado FiltroEntradaHttp antes de avanzar. Lo examinado y no consumido sigue
    // ahí para la lectura siguiente; al completar, ya no lo lee nadie. La salida (las respuestas) no se toca.
    public sealed class EntradaConexionBorrable(PipeReader interna) : PipeReader
    {
        // Lo devuelto por la última lectura que aún no se ha consumido (válido hasta que se consume o se completa).
        private ReadOnlySequence<byte> _pendiente;
        private bool _hasPendiente;
        private bool _hasLecturaActiva;
        private bool _isCompletada;

        // Envuelve la entrada de la conexión, la deja a Kestrel y, al volver, pone a cero lo que quede (Terminar).
        public static async Task ConEntradaBorrableAsync(Microsoft.AspNetCore.Connections.ConnectionContext conexion, Microsoft.AspNetCore.Connections.ConnectionDelegate siguiente)
        {
            EntradaConexionBorrable entrada = new(conexion.Transport.Input);
            conexion.Transport = new Duplex(entrada, conexion.Transport.Output);
            try
            {
                await siguiente(conexion).ConfigureAwait(false);
            }
            finally
            {
                entrada.Terminar();
            }
        }

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            ReadResult leido = await interna.ReadAsync(cancellationToken).ConfigureAwait(false);
            Anotar(leido);
            return leido;
        }

        public override bool TryRead(out ReadResult result)
        {
            if (!interna.TryRead(out result))
                return false;

            Anotar(result);
            return true;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            if (_hasPendiente)
            {
                Borrar(_pendiente.Slice(0, consumed));
                _pendiente = _pendiente.Slice(consumed);
                if (_pendiente.IsEmpty)
                {
                    _pendiente = default;
                    _hasPendiente = false;
                }
            }

            _hasLecturaActiva = false;
            interna.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => interna.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            BorrarPendiente();
            _isCompletada = true;
            interna.Complete(exception);
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            BorrarPendiente();
            _isCompletada = true;
            return interna.CompleteAsync(exception);
        }

        // La conexión ha terminado (el middleware de la conexión, al volver Kestrel): lo que quede sin consumir, a cero. Kestrel
        // no siempre completa la entrada (una petición rechazada: lo que sobra de un Content-Length corto se toma por otra
        // petición y se aborta la conexión; medido: 1 copia en reposo) y después la conexión completa la entrada original,
        // por debajo de este envoltorio, y sus bloques vuelven al pool sin borrar. Aquí Kestrel ya no lee y la entrada
        // original aún no se ha completado: los bloques siguen siendo suyos, incluidos los que el socket escribió en el pipe
        // después de la última lectura de Kestrel (p. ej. un cuerpo cortado con Content-Length mayor que lo enviado o rechazado
        // antes de leer el cuerpo).
        public void Terminar() => BorrarPendiente();

        private void Anotar(ReadResult leido)
        {
            _pendiente = leido.Buffer;
            _hasPendiente = true;
            _hasLecturaActiva = true;
        }

        private void BorrarPendiente()
        {
            if (_hasPendiente)
            {
                SequencePosition fin = _pendiente.End;
                Borrar(_pendiente);
                _pendiente = default;
                _hasPendiente = false;
                if (_hasLecturaActiva)
                {
                    _hasLecturaActiva = false;
                    try
                    {
                        interna.AdvanceTo(fin);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
                    {
                        // Flujo normal: el transporte pudo completar o abortar la entrada por debajo antes de cerrar.
                        DepuracionInterna.Escribir($"entrada interna ya cerrada al avanzar lectura pendiente: {ex.Message}");
                    }
                }
            }

            if (_isCompletada)
                return;

            try
            {
                while (interna.TryRead(out ReadResult resto))
                {
                    Borrar(resto.Buffer);
                    interna.AdvanceTo(resto.Buffer.End);
                    if (resto.IsCompleted || resto.Buffer.IsEmpty)
                        break;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
            {
                // Flujo normal: la entrada interna ya se había completado o abortado por fallo del socket o plazo del servidor.
                DepuracionInterna.Escribir($"entrada interna ya completada o abortada al drenar cierre: {ex.Message}");
            }
        }

        private static void Borrar(ReadOnlySequence<byte> bytes)
        {
            foreach (ReadOnlyMemory<byte> bloque in bytes)
                MemoryMarshal.AsMemory(bloque).Span.Clear();
        }

        private sealed class Duplex(PipeReader input, PipeWriter output) : IDuplexPipe
        {
            public PipeReader Input { get; } = input;

            public PipeWriter Output { get; } = output;
        }
    }
}
