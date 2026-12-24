# ¿Por qué no…?

[English](por-que-no_EN.md)

**Los «no» de esta página no son dejadez.** native_ssh no añade protecciones que solo parecen seguras, porque una falsa sensación de seguridad es peor que ninguna. Lo que sí hace está medido y fijado con pruebas:
- los secretos y el contenido se borran de la memoria al dejar de usarse, salvo en los casos medidos que cuenta [Seguridad](seguridad.md#secretos-en-memoria), con un escáner que lo comprueba herramienta por herramienta, en Debug y en el binario publicado;
- el modo solo lectura rechaza las escrituras antes de enviar nada al servidor;
- nunca se conecta a un servidor que no esté en `known_hosts`.

Los detalles, con sus cifras y sus límites, están en [Seguridad](seguridad.md). Además, desde la 2.5.0, las descargas van con sumas que firma el autor.

### ¿Por qué no hay listas de órdenes permitidas o prohibidas?

Una lista de órdenes prohibidas parece segura, pero una expresión regular compara texto, y la misma orden se puede escribir de muchas formas. Con una regla que bloquea `rm -rf`:

```
Regla:   rm\s+-rf
Bloquea: rm -rf /tmp/ejemplo
Pasa:    rm -r -f /tmp/ejemplo                                 # las opciones por separado
Pasa:    r\m -rf /tmp/ejemplo                                  # bash quita la barra
Pasa:    c=rm; $c -rf /tmp/ejemplo                             # la orden en una variable
Pasa:    a=r; b=m; $a$b -rf /tmp/ejemplo                       # la orden partida en variables
Pasa:    echo cm0gLXJmIC90bXAvZWplbXBsbw== | base64 -d | sh    # la orden codificada
```

Todas hacen lo mismo. Cada forma nueva pide una regla nueva y la lista nunca queda completa: solo se acumulan parches.

**Si native_ssh bloquea, el modelo busca otra vía.** Un razonamiento como este (ilustrativo, no un registro real) basta:

> «native_ssh ha rechazado la orden por una regla. La tarea sigue pendiente y tengo una terminal: la lanzo con `ssh usuario@servidor '…'`.»

La orden se ejecuta igual, pero sin ninguna protección de native_ssh: sin escrituras comprobadas, sin plazos, sin tratamiento de secretos y sin modo solo lectura. El bloqueo no evitó nada; solo empeoró el camino.

#### ¿Y si se bloquea `ssh` en el cliente con una expresión regular?

Supón una regla del cliente que rechaza las órdenes de terminal que empiezan por `ssh` (`^ssh\b`):

```
ssh usuario@servidor uptime              # rechazada por la regla
c=ssh; $c usuario@servidor uptime        # no empieza por «ssh»: la regla no la ve y se ejecuta
```

Al modelo le basta con guardar el nombre en una variable. Lo mismo pasa con `/usr/bin/ssh`, `env ssh` o `bash -c 'ssh …'`. Cada regla añade complejidad y una falsa sensación de seguridad, y ninguna cierra la puerta. Un cliente que valora cada orden con un análisis más completo que una expresión regular, como un clasificador, es otra cosa: aquí se habla de las listas por expresiones.

**Lo que haría falta para filtrar de verdad.** Para que una lista no se pudiera saltar, native_ssh tendría que:
- interpretar las comillas, las barras y los escapes igual que bash;
- seguir todas las variables, funciones y alias definidos antes, en un shell persistente que dura toda la sesión;
- unir las órdenes partidas entre variables (`a=r; b=m; $a$b -rf …`);
- resolver las sustituciones (`$(…)`, `` `…` ``), `eval` y los `here-docs`;
- descodificar lo que llegue en base64, hexadecimal o comprimido;
- vigilar los scripts que se escriben en un archivo y se ejecutan después;
- entender los intérpretes (`python -c`, `perl -e`, `awk`…);
- saber que una copia de `rm` con otro nombre sigue siendo `rm`.

Es reescribir bash dentro de native_ssh, y aun así no se puede saber de antemano qué hará un programa que genera su propia orden al ejecutarse. **Y todo eso se salta con un `ssh usuario@destino` desde la terminal**, fuera de native_ssh.

Si la conclusión es «que no se bloquee con listas y lo decida el cliente con su propio sistema», ese es exactamente el diseño de native_ssh: aprobar o rechazar órdenes es tarea del cliente MCP, no de la herramienta.

**Lo que sí limita:**
- los permisos de la cuenta remota: lo que la cuenta no puede hacer, no lo hace nadie con ella;
- el modo solo lectura de native_ssh, que no mira el texto de la orden, sino qué herramienta se usa: las que pueden escribir (también `ssh_exec`, entero) se rechazan antes de enviar nada.

*(Comprobado en seco el 2026-11-23 con bash y grep, sin ejecutar `rm`: qué formas pasan cada regla, que bash resuelve `r\m` a `rm`, y que la variable, la concatenación y la copia del binario ejecutan la orden).*

### ¿Por qué no se impide usar `ssh_input` con `secreto=true` para ocultar órdenes?

`secreto=true` sirve para que una contraseña o un token no se filtren: lo enviado se registra como secreto de la sesión, y native_ssh lo tapa en sus respuestas y en su log. Funciona igual con cualquier texto. El modelo podría abrir un `bash` con `ssh_exec` (queda en `Ejecutando`, esperando su entrada), mandarle órdenes con `ssh_input` y `secreto=true` y leer lo que devuelven con `ssh_output`; o registrar como secreto una cadena común. En los dos casos, native_ssh tapa en sus respuestas y en su log el texto enviado, no lo que devuelven las órdenes, salvo donde lo repitan. Si se manda `/home` como contraseña, cada ruta que lo contenga, en un listado o en un error, sale con la marca del secreto oculto: es lo que se pidió.

Es una pirueta conocida, no una forma de romper native_ssh: `secreto=true` hace justo lo que promete, también con un texto que no es una contraseña. No es el uso esperado, pero no se impide, porque así está pensada la funcionalidad. Distinguir un secreto de una orden es adivinar la intención del modelo, y native_ssh no vigila intenciones: si el modelo quiere ocultar su flujo, o el usuario se lo pide, es cosa de ellos. Lo que native_ssh promete es que lo marcado como secreto no salga en sus respuestas ni en su log. Tapar de más es el lado seguro.

Lo que no se pierde:
- el cliente MCP guarda cada llamada con sus argumentos, también el texto enviado como secreto (comprobado en Claude Code, en su transcripción, y en Antigravity, en la suya). Ahí se ve la secuencia entera: el `ssh_exec` que abre el `bash` y cada `ssh_input` y `ssh_output` a su id;
- el servidor ve la orden real: `ps` mientras corre, y sudo, auditd y sshd según su configuración ([Seguridad](seguridad.md), «El rastro en el servidor»). Un shell interactivo anidado la guarda en su historial al salir ([Limitaciones](limitaciones.md));
- `ssh_status` enseña la petición del `bash`, con su id, su estado y los segundos que lleva; cada `ssh_input`, no.

Para limitar lo que puede hacer el modelo, lo mismo que en el resto: la cuenta con los permisos justos, la aprobación del cliente y, si solo debe consultar, el modo solo lectura, que rechaza `ssh_input` entero.

### ¿Por qué no avisa de que el modelo ha estropeado su shell?

Porque hay mil formas de hacerlo y cada aviso sería un parche más. native_ssh comprueba sus propias operaciones (escribir, leer, reemplazar, transferir, fijar el directorio) y dice si fallaron, y también si el shell se ha cerrado. El estado en que el modelo deja su shell no lo vigila.

Un ejemplo, comprobado con el binario:

```
grep() { echo "no hay nada"; }     # el modelo define una función con el nombre de un programa
grep root /etc/passwd              # responde «no hay nada», con código 0
```

native_ssh devuelve lo que ha pasado en ese shell, porque eso es lo que se le pide. Puede ser un error o justo lo que se quería probar, y distinguirlo es cosa de quien ha escrito la orden. Lo que da es con qué salir de ahí:
- `ssh_search` y las demás lecturas van por su propio canal, no por ese shell, y encuentran la línea;
- `ssh_output` enseña una orden que no acaba y `ssh_cancel` sale de ella;
- `ssh_reset_shell` abre un shell nuevo en el mismo directorio, sin esa función ni las variables que se hubieran tocado.

**Límite:** si el modelo toca a propósito la maquinaria del shell (una trampa `DEBUG` con `extdebug`, por ejemplo), los resultados pueden no ser exactos. Los casos, en [Seguridad](seguridad.md) («Lo que no promete») y en [Limitaciones](limitaciones.md).

### ¿Por qué no se protege frente a root o SYSTEM?

Porque ningún programa puede. root en Linux, y SYSTEM y los administradores en Windows, tienen acceso a la memoria y a los archivos de todo lo que corre en su máquina, también a los de native_ssh. No es un fallo suyo, sino cómo funcionan los sistemas operativos: quien controla esas cuentas controla la máquina.

Lo que sí hace en Linux es cerrarse a los demás programas de tu usuario. Con native_ssh en marcha, leer `/proc/<pid>/environ` o `/proc/<pid>/mem` desde otro proceso tuyo da «Permission denied» (los límites, en [Seguridad](seguridad.md)).

### ¿Por qué en Windows no cierra su memoria a los demás programas de tu usuario?

Porque todavía no está hecho. Un programa de Windows puede limitarlo con una lista de acceso sobre su propio proceso (KeePassXC lo hace así), y frenaría a los demás programas de tu usuario, no a un administrador. Queda para una versión posterior.

Mientras tanto, en Windows, otro programa que corra con tu usuario puede leer la memoria de native_ssh, y con ella las credenciales que le hayas dado por variables de entorno. Usar el paquete de Linux dentro de WSL2 no lo evita: desde Windows, cualquier programa tuyo puede entrar ahí como root, sin contraseña (`wsl -u root`).

### ¿Por qué no guarda él las claves de host nuevas?

Porque la primera conexión es justo el momento en que nadie ha comprobado a quién tiene delante. Un cliente que acepta la clave nueva por su cuenta se conecta igual al servidor de verdad y a uno que se hace pasar por él, y le manda lo que venga detrás: órdenes, archivos, la contraseña de sudo. native_ssh para ahí: no conecta, y el error lleva la huella de la clave para que la compruebes tú contra una fuente fiable (la consola del proveedor, el administrador del servidor) y la guardes tú.

Tampoco se lo deja al modelo: los textos que lee le dicen que no la añada, ni aunque le digas que ya la has comprobado.

**Límite:** native_ssh responde de lo que hace él. El modelo podría añadirla por otra vía, por ejemplo con `ssh-keyscan` en su terminal, si tu cliente MCP se lo permite.

### ¿Por qué los textos que lee el modelo están en español?

Porque son su contrato con el modelo. Las instrucciones, las descripciones de las herramientas, los errores y los temas de `ssh_guide` se han escrito, corregido y probado en español. Una traducción sería otro contrato, que habría que volver a probar entero. La documentación sí está en inglés: cada `X.md` tiene su `X_EN.md`.
