using System.Buffers;
using System.Reflection;
using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // El escritor del canal del shell: como ArrayBufferWriter, pero sin dejar copias al crecer ni tras Clear.
    public sealed class EscritorBorrableTests
    {
        private static byte[] Array(EscritorBorrable escritor) =>
            (byte[])typeof(EscritorBorrable).GetField("_bufer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(escritor)!;

        // Al crecer, el array anterior se pone a cero (ArrayBufferWriter lo soltaba con lo escrito) y lo escrito pasa entero.
        [Fact]
        public void AlCrecer_ElArrayAnteriorQuedaACero()
        {
            // Arrange
            EscritorBorrable escritor = new(8);
            "secreto"u8.CopyTo(escritor.GetSpan(7));
            escritor.Advance(7);
            byte[] anterior = Array(escritor);

            // Act
            Span<byte> mas = escritor.GetSpan(100);
            "!"u8.CopyTo(mas);
            escritor.Advance(1);

            // Assert
            _ = anterior.Should().OnlyContain(b => b == 0);
            _ = escritor.WrittenSpan.ToArray().Should().Equal("secreto!"u8.ToArray());
            _ = escritor.Capacity.Should().BeGreaterThanOrEqualTo(107);
        }

        // Clear pone a cero todo lo escrito desde el Clear anterior, también lo que un envío más largo dejó antes de que
        // ResetWrittenCount lo pisara con otro más corto.
        [Fact]
        public void Clear_BorraTambienLoDeEnviosAnteriores()
        {
            // Arrange
            EscritorBorrable escritor = new(64);
            "comando largo anterior"u8.CopyTo(escritor.GetSpan());
            escritor.Advance(22);
            escritor.ResetWrittenCount();
            "clave"u8.CopyTo(escritor.GetSpan());
            escritor.Advance(5);

            // Act
            escritor.Clear();

            // Assert
            _ = Array(escritor).Should().OnlyContain(b => b == 0);
            _ = escritor.WrittenCount.Should().Be(0);
        }

        [Fact]
        public void Advance_MasDeLoDisponible_Lanza()
        {
            // Arrange
            EscritorBorrable escritor = new(4);

            // Act
            Action avanzar = () => escritor.Advance(5);

            // Assert
            _ = avanzar.Should().Throw<ArgumentOutOfRangeException>();
        }

        // Un envío enorme no deja su búfer fijado mientras viva el canal: Clear lo devuelve al tamaño inicial, y el array que suelta
        // queda a cero. Por debajo del tope conserva lo que creció (la reserva evita realojar en cada comando).
        [Fact]
        public void Clear_TrasCrecerPorEncimaDelTope_VuelveAlTamanoInicialConElAnteriorACero()
        {
            // Arrange
            EscritorBorrable escritor = new(64);
            escritor.Write(new byte[EscritorBorrable.MaxBytesRetenidos / 2]);
            int pequena = escritor.Capacity;
            escritor.Clear();
            int trasPequeno = escritor.Capacity;
            byte[] enorme = new byte[EscritorBorrable.MaxBytesRetenidos + 1];
            enorme.AsSpan().Fill(0x5A);
            escritor.Write(enorme);
            byte[] grande = Array(escritor);

            // Act
            escritor.Clear();

            // Assert
            _ = trasPequeno.Should().Be(pequena);
            _ = escritor.Capacity.Should().Be(64);
            _ = grande.AsSpan().IndexOfAnyExcept((byte)0).Should().Be(-1, "lo soltado se pone a cero");
        }
    }
}
