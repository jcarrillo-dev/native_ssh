using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Ssh;

namespace NativeSsh.Test.Ssh
{
    // El lector de stdout de un canal exec con flujos (CanalExecSshNet.Recibir) sigue leyendo tras abortarse el canal (la
    // cancelación, el plazo o el cierre de la sesión), para no dejar lo que llega acumulándose en SSH.NET, pero no escribe nada
    // más en la salida: quien llamó puede haberla soltado. Es privado (solo lo llama la copia de flujos): por reflexión, con un
    // origen que da su segundo trozo después de que se aborte.
    public sealed class CanalExecRecibirTrasAbortarTests
    {
        [Fact]
        public void Recibir_TrasAbortar_NoEscribeNadaMasEnLaSalida()
        {
            // Arrange: el primer trozo pasa del final que se retiene (1024 bytes) y se copia en parte; el segundo llega abortado.
            const string Nonce = "0123456789abcdef0123456789abcdef";
            MethodInfo recibir = typeof(CanalExecSshNet).GetMethod("Recibir", BindingFlags.NonPublic | BindingFlags.Static)!;
            Type tipoControl = typeof(CanalExecSshNet).GetNestedType("ControlLectura", BindingFlags.NonPublic)!;
            object control = Activator.CreateInstance(tipoControl, int.MaxValue)!;
            MethodInfo abortar = tipoControl.GetMethod("Abortar")!;
            byte[] primero = Encoding.ASCII.GetBytes($"__NS_EXEC_{Nonce}\n{new string('a', 3000)}");
            byte[] segundo = Encoding.ASCII.GetBytes(new string('b', 3000));
            using TrozosConAborto origen = new([primero, segundo], () => _ = abortar.Invoke(control, null));
            using MemoryStream destino = new();

            // Act
            _ = recibir.Invoke(null, [origen, destino, null, control]);

            // Assert
            string escrito = Encoding.ASCII.GetString(destino.ToArray());
            _ = escrito.Should().Contain("aaaa", "lo que llegó antes de abortar se copia como siempre");
            _ = escrito.Should().NotContain("b", "tras abortar, nada más va a la salida");
        }

        // Da sus trozos uno por lectura, y antes del segundo llama a 'antesDelSegundo'; después, el final del flujo.
        private sealed class TrozosConAborto(byte[][] trozos, Action antesDelSegundo) : Stream
        {
            private int _siguiente;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_siguiente >= trozos.Length)
                    return 0;
                if (_siguiente == 1)
                    antesDelSegundo();

                byte[] trozo = trozos[_siguiente++];
                trozo.CopyTo(buffer, offset);
                return trozo.Length;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
