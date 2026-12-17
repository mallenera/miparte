#!/usr/bin/env bash
# Prepara una instancia Ubuntu 24.04 de Lightsail para las APIs (una sola vez, como el usuario ubuntu):
#   sudo bash preparar-servidor.sh "<clave pública SSH del despliegue>"
# Instala Docker, activa las actualizaciones de seguridad automáticas (con reinicio a las 04:30 si hacen falta),
# añade 1 GB de swap (la instancia de 7 $ tiene ~1 GB de RAM), endurece SSH, instala fail2ban y crea el usuario
# «despliegue», el único que usa GitHub Actions, con la carpeta /opt/miparte. Es idempotente: se puede repetir.
set -euo pipefail

if [[ $EUID -ne 0 ]]; then echo "Ejecútalo con sudo." >&2; exit 1; fi
clave_despliegue="${1:-}"
if [[ -z "$clave_despliegue" || "$clave_despliegue" != ssh-* ]]; then
  echo "Uso: sudo bash preparar-servidor.sh \"ssh-ed25519 AAAA... despliegue-github\"" >&2
  exit 1
fi

export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get -y upgrade
# docker.io y docker-compose-v2 son paquetes de Ubuntu: así los parches de Docker llegan con unattended-upgrades.
apt-get -y install docker.io docker-compose-v2 unattended-upgrades fail2ban
systemctl enable --now docker

# Actualizaciones de seguridad automáticas, con reinicio de madrugada si el kernel lo pide (los contenedores
# vuelven solos: restart: unless-stopped).
cat > /etc/apt/apt.conf.d/20auto-upgrades <<'EOF'
APT::Periodic::Update-Package-Lists "1";
APT::Periodic::Unattended-Upgrade "1";
APT::Periodic::AutocleanInterval "7";
EOF
cat > /etc/apt/apt.conf.d/52miparte-unattended <<'EOF'
Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-Time "04:30";
EOF

# Swap: con ~1 GB de RAM, un pico (arranque de las dos APIs a la vez, docker load) no debe tumbar nada.
if ! swapon --show | grep -q /swapfile; then
  fallocate -l 1G /swapfile
  chmod 600 /swapfile
  mkswap /swapfile
  swapon /swapfile
  grep -q '^/swapfile' /etc/fstab || echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi
echo 'vm.swappiness=10' > /etc/sysctl.d/90-miparte.conf
sysctl --system > /dev/null

# SSH solo con clave y sin root. Lightsail ya lo trae así; se fija por si cambia la imagen.
cat > /etc/ssh/sshd_config.d/90-miparte.conf <<'EOF'
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin no
MaxAuthTries 3
EOF
systemctl reload ssh

# fail2ban: bloquea durante una hora las IPs que fallan el SSH repetidamente.
cat > /etc/fail2ban/jail.d/miparte.conf <<'EOF'
[sshd]
enabled = true
maxretry = 5
bantime = 1h
EOF
systemctl enable --now fail2ban
systemctl restart fail2ban

# Rotación de logs de Docker por defecto (los servicios del compose ya la fijan; esto cubre el resto).
if [[ ! -f /etc/docker/daemon.json ]]; then
  cat > /etc/docker/daemon.json <<'EOF'
{ "log-driver": "json-file", "log-opts": { "max-size": "10m", "max-file": "3" } }
EOF
  systemctl restart docker
fi

# Usuario de despliegue: solo entra con la clave de GitHub Actions. Pertenecer al grupo docker equivale a ser
# root en la máquina, así que esa clave privada se guarda únicamente como secreto de GitHub.
if ! id despliegue &>/dev/null; then
  adduser --disabled-password --gecos "" despliegue
fi
usermod -aG docker despliegue
install -d -m 700 -o despliegue -g despliegue /home/despliegue/.ssh
echo "$clave_despliegue" > /home/despliegue/.ssh/authorized_keys
chown despliegue:despliegue /home/despliegue/.ssh/authorized_keys
chmod 600 /home/despliegue/.ssh/authorized_keys

# Carpeta de la aplicación: compose, Caddyfile y secretos (solo legibles por despliegue).
install -d -m 750 -o despliegue -g despliegue /opt/miparte
install -d -m 750 -o despliegue -g despliegue /opt/miparte/secretos

echo
echo "Servidor preparado. Siguiente paso: crear en /opt/miparte los ficheros .env, core.env y asistente.env y copiar"
echo "secretos/supabase-ca.crt (ver docs/despliegue.md, sección Lightsail)."
