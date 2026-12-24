namespace NativeSsh.Comun
{
    // La salida de errores (stderr): Console.Error pasa a ser esta antes de que nada escriba en ella
    // (Arranque.PrepararSalidaDeErrores), así que el log de consola, la traza interna de Debug y los mensajes del arranque
    // escriben aquí. Ninguna escritura espera a que se lea stderr: cada una (una entrada del log, una línea de la traza, un
    // mensaje) es una entrada de una cola que escribe un hilo propio, entera y en orden, así que tampoco se cortan entre sí.
    // Si quien lanzó native_ssh no lee stderr (MCP deja al cliente ignorar el log), el hilo se queda esperando a poder escribir
    // y, con la cola en su tope, lo que llega se descarta y se cuenta; cuando vuelve a poder escribir, una línea dice cuántas
    // entradas se descartaron. Antes el log escribía en la consola de .NET: con stderr lleno, su cola se llenaba y quien
    // registraba esperaba, y en Linux y macOS .NET escribe stdout y stderr de consola bajo el mismo candado
    // (ConsolePal.Unix.WriteFromConsoleStream, lock (Console.Out)), así que las respuestas también esperaban.
    // Dónde escribe el hilo depende del sistema (Destino, en un archivo por sistema): en Linux y en los demás Unix, el
    // descriptor 2 con write(), sin pasar por la consola de .NET; en Windows, por el Console.Error que había.
    // Un fallo al escribir (stderr cerrado, o lleno con el descriptor en modo no bloqueante) descarta esa entrada y se cuenta:
    // no hay otro sitio donde decirlo.
    internal sealed partial class SalidaErrores : TextWriter
    {
        // Lo más que se guarda sin escribir, en caracteres: unas 256 KiB de log, más los 64 KiB del tubo, para un cliente que lee
        // stderr tarde; si no lo lee nunca, como mucho eso en memoria. Una entrada mayor entra si la cola está vacía.
        internal const int MaxCaracteresEnCola = 256 * 1024;

        // Lo que se espera al salir del proceso a que se escriba lo que queda (Vaciar): si nadie lee stderr, no se espera más.
        internal static readonly TimeSpan PlazoVaciado = TimeSpan.FromMilliseconds(500);

        private static readonly System.Text.Encoding Utf8SinMarca = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // El errno de una escritura que interrumpió una señal antes de escribir nada: se repite.
        private const int Eintr = 4;

        private readonly Lock _candado = new();
        private readonly Queue<string> _cola = new();
        private readonly SemaphoreSlim _pendientes = new(0);

        // Puesto: nada en la cola ni a medio escribir.
        private readonly ManualResetEventSlim _alDia = new(initialState: true);
        private readonly Action<string> _destino;
        private int _caracteres;
        private int _descartadas;

        // destino: escribe una entrada entera; puede esperar (stderr lleno) o lanzar (stderr cerrado). Lo llama solo el hilo de
        // la cola.
        internal SalidaErrores(Action<string> destino)
        {
            _destino = destino;
            Thread hilo = new(EscribirCola) { IsBackground = true, Name = "native_ssh stderr" };
            hilo.Start();
        }

        public override System.Text.Encoding Encoding => Utf8SinMarca;

        // El texto de la línea que dice cuántas entradas se descartaron.
        internal static string Aviso(int descartadas) =>
            $"native_ssh: se descartaron {descartadas} entradas del log porque la salida de errores no se leía.{Environment.NewLine}";

        public override void Write(char value) => Encolar(value.ToString());

        public override void Write(string? value) => Encolar(value);

        public override void Write(char[] buffer, int index, int count) => Encolar(new string(buffer, index, count));

        public override void Write(ReadOnlySpan<char> buffer) => Encolar(buffer.ToString());

        public override void WriteLine() => Encolar(NewLine);

        // La línea con su salto, en una sola entrada (la de serie hace dos escrituras: el texto y el salto).
        public override void WriteLine(string? value) => Encolar(string.Concat(value, NewLine));

        public override void WriteLine(ReadOnlySpan<char> buffer) => Encolar(string.Concat(buffer, NewLine));

        // Nada que vaciar aquí: el hilo escribe en cuanto puede. Esperar a que se escriba lo de la cola sería volver a depender
        // de que se lea stderr.
        public override void Flush()
        {
        }

        // Al salir del proceso: lo que quede, como mucho 'plazo' (con el aviso de lo descartado, si lo hay).
        internal bool Vaciar(TimeSpan plazo)
        {
            lock (_candado)
                if (_descartadas > 0)
                    EncolarAvisoBajoCandado();

            return _alDia.Wait(plazo);
        }

        private void Encolar(string? texto)
        {
            if (string.IsNullOrEmpty(texto))
                return;

            lock (_candado)
            {
                if (_caracteres > 0 && _caracteres + texto.Length > MaxCaracteresEnCola)
                {
                    _descartadas++;
                    return;
                }

                // Lo descartado se dice delante de la primera entrada que vuelve a caber, en su sitio.
                if (_descartadas > 0)
                    EncolarAvisoBajoCandado();
                Meter(texto);
            }
        }

        private void EncolarAvisoBajoCandado()
        {
            Meter(Aviso(_descartadas));
            _descartadas = 0;
        }

        private void Meter(string texto)
        {
            _cola.Enqueue(texto);
            _caracteres += texto.Length;
            _alDia.Reset();
            _ = _pendientes.Release();
        }

        // Una escritura en el descriptor (write(), en los sistemas que lo usan: SalidaErrores.Linux.cs y SalidaErrores.Unix.cs):
        // los bytes que escribió, o -1 con el error en 'errno'.
        internal delegate nint EscrituraDescriptor(ReadOnlySpan<byte> bytes, out int errno);

        // La entrada entera, en tantas escrituras como haga falta; un error (salvo una interrupción) lanza: la entrada se descarta.
        // Una escritura que no escribe nada (write() devuelve 0 con bytes por escribir) también lanza: repetirla no avanza, y antes
        // el hilo se quedaba en ella para siempre, en un bucle activo, sin vaciar la cola.
        internal static void EscribirEntera(ReadOnlySpan<byte> bytes, EscrituraDescriptor escribir)
        {
            int escritos = 0;
            while (escritos < bytes.Length)
            {
                nint n = escribir(bytes[escritos..], out int errno);
                if (n > 0)
                    escritos += (int)n;
                else if (n == 0)
                    throw new IOException("write en la salida de errores no escribió nada.");
                else if (errno != Eintr)
                    throw new IOException($"write en la salida de errores: errno {errno}.");
            }
        }

        // El hilo de la cola. Nunca deja escapar una excepción (tumbaría el proceso): un fallo al escribir descarta la entrada.
        private void EscribirCola()
        {
            while (true)
            {
                // Una entrada por cada Release (Meter), así que la cola no está vacía; el semáforo no se libera nunca.
                _pendientes.Wait();
                string texto;
                lock (_candado)
                {
                    texto = _cola.Dequeue();
                    _caracteres -= texto.Length;
                }

                bool isEscrita;
                try
                {
                    _destino(texto);
                    isEscrita = true;
                }
                catch (Exception)
                {
                    // Flujo normal: stderr cerrado ('2>&-', o el lector se fue) o lleno en modo no bloqueante. No hay otro sitio
                    // donde decirlo: la entrada se descarta y se cuenta.
                    isEscrita = false;
                }

                lock (_candado)
                {
                    if (!isEscrita)
                        _descartadas++;
                    else if (_cola.Count == 0 && _descartadas > 0)
                        // Se puede escribir otra vez y no queda nada delante: se dice ya lo descartado.
                        EncolarAvisoBajoCandado();

                    if (_cola.Count == 0)
                        _alDia.Set();
                }
            }
        }
    }
}
