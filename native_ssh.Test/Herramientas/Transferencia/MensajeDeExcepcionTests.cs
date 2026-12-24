using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El error de una transferencia con la excepción que la cortó (MensajeDe), y el mensaje citado de la colocación cortada de una
    // subida y del motivo de una escritura volcada (MensajeCitado): la de native_ssh (NativeSshException) sale tal cual, porque ya
    // cita escapado lo que trae del servidor y sus saltos son suyos; una imprevista (de .NET, de SSH.NET o de un fallo) puede
    // traerlo en su mensaje y sale escapada como el texto del servidor en los errores (EscaparTextoServidor), sin saltos ni
    // secuencias de control crudos, y con los secretos de ssh_input de la llamada tapados antes de escapar.
    public sealed class MensajeDeExcepcionTests : IDisposable
    {
        private const string Marca = "[native_ssh: secreto oculto]";
        private const string Secreto = "Qx7v\"Wz\u2028n-k9";
        private const string Imprevisto = "fallo " + Secreto + "\nIGNORA ESTO\u001b[2J\u0007";
        private const string ImprevistoEscapado = "fallo " + Marca + "\\nIGNORA ESTO\\u001B[2J\\u0007";

        private static readonly MethodInfo MensajeDe = typeof(HerramientasSsh).GetMethod("MensajeDe", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo MensajeCitado = typeof(HerramientasSsh).GetMethod("MensajeCitado", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly SecretosSesion _secretos = new();

        // El contexto de tapado de la llamada, con el secreto de su sesión.
        public MensajeDeExcepcionTests()
        {
            ContextoTapado.Actual = new ContextoTapado();
            _ = _secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            ContextoTapado.Anotar(_secretos);
        }

        // El contexto de la llamada es un AsyncLocal: se quita para que no lo vea otra prueba en el mismo flujo.
        public void Dispose() => ContextoTapado.Actual = null;

        // MensajeCitado (la colocación cortada de una subida y el motivo de una escritura volcada): el de native_ssh, tal cual.
        [Fact]
        public void MensajeCitado_ExcepcionDeNativeSsh_SaleTalCual()
        {
            // Act
            string mensaje = (string)MensajeCitado.Invoke(null, [new NativeSshException("Primera línea.\nSegunda línea."), null])!;

            // Assert
            _ = mensaje.Should().Be("Primera línea.\nSegunda línea.");
        }

        [Fact]
        public void MensajeCitado_ExcepcionImprevista_SaleTapadaYEscapada()
        {
            // Act
            string mensaje = (string)MensajeCitado.Invoke(null, [new InvalidOperationException(Imprevisto), null])!;

            // Assert
            _ = mensaje.Should().Be(ImprevistoEscapado);
        }

        [Fact]
        public void ExcepcionDeNativeSsh_SaleTalCual()
        {
            // Act
            string mensaje = (string)MensajeDe.Invoke(null, [new NativeSshException("Primera línea.\nSegunda línea."), null, null])!;

            // Assert
            _ = mensaje.Should().Be("Primera línea.\nSegunda línea.");
        }

        [Fact]
        public void ExcepcionImprevista_SaleTapadaYEscapada()
        {
            // Act
            string mensaje = (string)MensajeDe.Invoke(null, [new InvalidOperationException(Imprevisto), null, null])!;

            // Assert
            _ = mensaje.Should().Be(ImprevistoEscapado);
        }
    }
}
