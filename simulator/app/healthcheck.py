"""Container health check: the Modbus server accepts connections on its site network address."""
import os
import socket

address = (os.getenv("MODBUS_BIND_HOST", "127.0.0.1"), int(os.getenv("MODBUS_PORT", "1502")))
socket.create_connection(address, 2).close()
