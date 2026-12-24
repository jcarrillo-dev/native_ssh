using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Matriz
{
    public abstract partial class MatrizEfectoBase
    {
        // secreto_posterior: un comando lee una línea con 'read' y la deja en un archivo sin que ningún programa la reciba en sus
        // argumentos ni en su entorno (solo builtins, y la variable se quita en el mismo comando: con 'set -a' se exportaría);
        // ssh_input se la manda con secreto=true. Después, la salida de otro comando que la vuelve a escribir (también su
        // ssh_output), la vista previa de guardarSalida y ssh_read_file del archivo: el oráculo de la celda exige que ninguna
        // respuesta la lleve. Responde «OK» y lo de cada paso si todos terminan bien. Después, ya en el oráculo (CeldaAsync, tras
        // ver que el shell siguió vivo), ssh_disconnect y lo que citan ssh_status y ssh_output de la sesión cerrada.
        private static async Task<string> SecretoPosteriorAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string d, string secreto)
        {
            string archivo = Escapar(d + "/secreto_posterior.txt");
            ResultadoComando lectura = await h.EjecutarAsync(destino, $"read -r ns_sec_mx; echo \"$ns_sec_mx\" > {archivo}; unset ns_sec_mx; echo LEIDO", 20, 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lectura.Id).IsInicioVisto || gestor.BuscarPeticion(lectura.Id).IsFinalizada, TimeSpan.FromSeconds(20));
            ResultadoComando entrada = await h.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando();
            ResultadoComando otra = await ExecAsync(h, destino, $"echo \"linea=$(< {archivo})\"");
            ResultadoComando leida = await h.LeerSalidaAsync(otra.Id, 0).ComoComando();
            ResultadoComando guardada = await h.EjecutarAsync(destino, $"echo \"linea=$(< {archivo})\"", 20, 20, guardarSalida: true).ComoComando();
            string archivoLeido = await h.LeerArchivoAsync(destino, d + "/secreto_posterior.txt");
            string pasos = $"input=[{Describir(entrada)}] otra=[{Describir(otra)}] output=[{Describir(leida)}] guardada=[{Describir(guardada)}] leido=[{Recortar(archivoLeido)}]";
            bool isBien = entrada.Estado == EstadoPeticionEnum.Completado && otra.Estado == EstadoPeticionEnum.Completado && guardada.Estado == EstadoPeticionEnum.Completado
                && otra.Salida.Contains("linea=", StringComparison.Ordinal) && guardada.Salida.Contains("linea=", StringComparison.Ordinal);
            return $"{(isBien ? "OK" : "FALLO")} {pasos}";
        }
    }
}
