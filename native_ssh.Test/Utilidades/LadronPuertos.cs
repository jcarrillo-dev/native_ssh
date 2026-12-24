using System.Net;
using System.Net.Sockets;

namespace NativeSsh.Test.Utilidades
{
    // Ocupa en 127.0.0.1, con una escucha de este proceso, el primer puerto que dé PuertosPruebas.Libre() en el flujo de la
    // prueba (su gancho es AsyncLocal), como otro que lo toma entre la sonda y la escucha; al liberarse quita el gancho y
    // cierra la escucha. Solo cuenta como robado el puerto que retiene: si ya lo tenía otro, no lo cuenta y Libre() prueba el
    // siguiente (antes lo contaba sin tenerlo, el otro lo soltaba y lo que se arrancaba escuchaba justo en él).
    internal sealed class LadronPuertos : IDisposable
    {
        private readonly List<TcpListener> _escuchas = [];
        private readonly Func<int, IDisposable?>? _duenoPasajero;

        // duenoPasajero: para las pruebas del propio ladrón, lo que tiene el puerto mientras el ladrón intenta tomarlo (otro
        // dueño que lo suelta justo después del intento, como el hijo que se llevó una copia de la sonda de Libre()).
        public LadronPuertos(Func<int, IDisposable?>? duenoPasajero = null)
        {
            _duenoPasajero = duenoPasajero;
            PuertosPruebas.AlDarLibrePrueba.Value = Robar;
        }

        public List<int> Robados { get; } = [];

        public void Dispose()
        {
            PuertosPruebas.AlDarLibrePrueba.Value = null;
            foreach (TcpListener escucha in _escuchas)
                escucha.Dispose();
        }

        // true: el puerto se puede dar (ya robó uno antes, o acaba de tomar este y lo retiene). false: lo tenía otro, que puede
        // soltarlo en cualquier momento; ni se cuenta ni se da.
        private bool Robar(int puerto)
        {
            if (Robados.Count > 0)
                return true;
            using (_duenoPasajero?.Invoke(puerto))
            {
                TcpListener escucha = new(IPAddress.Loopback, puerto);
                try
                {
                    escucha.Start();
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    // Flujo normal: otro lo tomó entre la sonda de Libre() y aquí; Libre() prueba el siguiente.
                    NativeSsh.Comun.DepuracionInterna.Escribir($"el ladrón no pudo tomar el puerto {puerto}: {ex.Message}");
                    escucha.Dispose();
                    return false;
                }

                _escuchas.Add(escucha);
            }

            Robados.Add(puerto);
            return true;
        }
    }
}
