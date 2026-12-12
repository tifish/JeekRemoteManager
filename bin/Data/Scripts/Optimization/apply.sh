set -eu

fail() {
    printf 'ERROR: %s\n' "$1" >&2
    exit 1
}

COLOR_ESCAPE=$(printf '\033')
COLOR_RESET="${COLOR_ESCAPE}[0m"
COLOR_FEATURE_DONE="${COLOR_ESCAPE}[1;32m"
COLOR_FEATURE_SKIPPED="${COLOR_ESCAPE}[1;33m"

warn() {
    printf 'WARNING: %s\n' "$1" >&2
}

info() {
    printf '%s\n' "$1"
}

feature_done() {
    printf '\n%s=== %s: complete ===%s\n\n' "$COLOR_FEATURE_DONE" "$1" "$COLOR_RESET"
}

feature_skipped() {
    printf '\n%s=== %s: skipped ===%s\n\n' "$COLOR_FEATURE_SKIPPED" "$1" "$COLOR_RESET"
}

is_enabled() {
    enabled_value=$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')
    case "$enabled_value" in
        true|1|yes|y)
            return 0
            ;;
        false|0|no|n)
            return 1
            ;;
        *)
            fail "Invalid boolean value '$1'. Use true or false."
            ;;
    esac
}

if [ "$(uname -s)" != "Linux" ]; then
    fail "This optimization script only supports Linux."
fi

if [ "$(id -u)" != "0" ]; then
    fail "Root privileges are required. Connect as root or run this script with a root account."
fi

if ! command -v systemctl >/dev/null 2>&1 || [ ! -d /run/systemd/system ]; then
    fail "systemd is required. OpenWrt/OpenRC systems are not supported by this script."
fi

APT_UPDATED=0
APT_LOCK_TIMEOUT=${APT_LOCK_TIMEOUT:-600}
ENABLE_FAIL2BAN=${ENABLE_FAIL2BAN:-true}
ENABLE_FIREWALL=${ENABLE_FIREWALL:-true}
ENABLE_AUTO_UPDATES=${ENABLE_AUTO_UPDATES:-true}
ENABLE_BBR=${ENABLE_BBR:-true}
ENABLE_KERNEL_TUNING=${ENABLE_KERNEL_TUNING:-true}
ENABLE_JOURNALD_LIMIT=${ENABLE_JOURNALD_LIMIT:-true}
ENABLE_TIME_SYNC=${ENABLE_TIME_SYNC:-true}
ENABLE_APT_AUTOREMOVE=${ENABLE_APT_AUTOREMOVE:-false}
ENABLE_COMMAND_COLORS=${ENABLE_COMMAND_COLORS:-true}

detect_package_manager() {
    if command -v apt-get >/dev/null 2>&1; then
        printf 'apt\n'
    elif command -v dnf >/dev/null 2>&1; then
        printf 'dnf\n'
    elif command -v yum >/dev/null 2>&1; then
        printf 'yum\n'
    else
        printf 'none\n'
    fi
}

# A freshly provisioned machine is usually still running unattended-upgrades, which
# holds the dpkg lock. Without a timeout apt-get exits 100 at once and `set -e` kills
# the whole run, so wait the background job out instead of failing the optimization.
apt_get() {
    apt-get -o DPkg::Lock::Timeout="$APT_LOCK_TIMEOUT" "$@"
}

apt_update_once() {
    if [ "$APT_UPDATED" -eq 0 ]; then
        export DEBIAN_FRONTEND=noninteractive
        apt_get update
        APT_UPDATED=1
    fi
}

install_packages() {
    package_manager=$(detect_package_manager)
    case "$package_manager" in
        apt)
            export DEBIAN_FRONTEND=noninteractive
            apt_update_once
            apt_get install -y "$@"
            ;;
        dnf)
            dnf install -y "$@"
            ;;
        yum)
            yum install -y "$@"
            ;;
        *)
            fail "No supported package manager found to install: $*"
            ;;
    esac
}

find_sshd() {
    for candidate in sshd /usr/sbin/sshd /usr/local/sbin/sshd; do
        if command -v "$candidate" >/dev/null 2>&1; then
            command -v "$candidate"
            return 0
        fi

        if [ -x "$candidate" ]; then
            printf '%s\n' "$candidate"
            return 0
        fi
    done

    return 1
}

detect_ssh_port() {
    if sshd_bin=$(find_sshd); then
        detected_port=$("$sshd_bin" -T 2>/dev/null | awk '$1 == "port" {print $2; exit}' || true)
        case "$detected_port" in
            ''|*[!0-9]*)
                ;;
            *)
                if [ "$detected_port" -ge 1 ] && [ "$detected_port" -le 65535 ]; then
                    printf '%s\n' "$detected_port"
                    return 0
                fi
                ;;
        esac
    fi

    printf '22\n'
}

configure_ufw() {
    ssh_port=$1

    ufw allow "${ssh_port}/tcp"
    ufw allow 443/tcp

    if ufw status 2>/dev/null | grep -qi '^Status: active'; then
        ufw reload
    else
        ufw --force enable
    fi

    info "ufw is enabled; allowed ${ssh_port}/tcp and 443/tcp."
}

configure_firewalld() {
    ssh_port=$1

    firewall-cmd --permanent --add-port="${ssh_port}/tcp"
    firewall-cmd --permanent --add-port=443/tcp
    firewall-cmd --reload
    systemctl enable firewalld >/dev/null 2>&1 || true

    info "firewalld is enabled; allowed ${ssh_port}/tcp and 443/tcp."
}

configure_firewall() {
    ssh_port=$1

    if command -v firewall-cmd >/dev/null 2>&1 && systemctl is-active --quiet firewalld 2>/dev/null; then
        configure_firewalld "$ssh_port"
        return 0
    fi

    if command -v ufw >/dev/null 2>&1; then
        configure_ufw "$ssh_port"
        return 0
    fi

    if [ "$(detect_package_manager)" = "apt" ]; then
        install_packages ufw
        configure_ufw "$ssh_port"
        return 0
    fi

    fail "No active firewalld or installable ufw was found; firewall was not enabled."
}

fail2ban_has_sshd_jail() {
    fail2ban-client status 2>/dev/null |
        awk -F: '/Jail list/ {print $2}' |
        tr ',' ' ' |
        grep -Eq '(^|[[:space:]])sshd([[:space:]]|$)'
}

ensure_fail2ban() {
    ssh_port=$1

    if ! command -v fail2ban-client >/dev/null 2>&1; then
        install_packages fail2ban
    fi

    # Always write a managed jail so the ban port follows the detected SSH port,
    # overriding any distro default sshd jail (e.g. Debian's port = ssh).
    mkdir -p /etc/fail2ban/jail.d
    cat > /etc/fail2ban/jail.d/jeekremote-sshd.conf <<EOF
# Managed by JeekRemoteManager.
[sshd]
enabled = true
port = $ssh_port
maxretry = 5
findtime = 10m
bantime = 1h
EOF

    systemctl enable fail2ban >/dev/null 2>&1 || true
    systemctl restart fail2ban

    if ! systemctl is-active --quiet fail2ban; then
        fail "fail2ban service is not active after setup."
    fi

    if fail2ban_has_sshd_jail; then
        info "fail2ban is enabled; managed sshd jail uses port ${ssh_port}."
    else
        warn "fail2ban is enabled, but the sshd jail was not reported by fail2ban-client."
    fi
}

set_or_append_key_value() {
    config_file=$1
    config_key=$2
    config_value=$3

    if [ -f "$config_file" ] && grep -Eq "^[[:space:]]*${config_key}[[:space:]]*=" "$config_file"; then
        sed -i "s|^[[:space:]]*${config_key}[[:space:]]*=.*|${config_key} = ${config_value}|" "$config_file"
    else
        printf '%s = %s\n' "$config_key" "$config_value" >> "$config_file"
    fi
}

enable_bbr() {
    if ! command -v sysctl >/dev/null 2>&1; then
        fail "sysctl is not available on this server."
    fi

    available_file=/proc/sys/net/ipv4/tcp_available_congestion_control
    if [ -r "$available_file" ] && ! grep -qw bbr "$available_file"; then
        if command -v modprobe >/dev/null 2>&1; then
            modprobe tcp_bbr 2>/dev/null || true
        fi
    fi

    if [ -r "$available_file" ] && ! grep -qw bbr "$available_file"; then
        available=$(cat "$available_file")
        fail "Kernel does not report BBR support. Available congestion controls: $available"
    fi

    bbr_config_file=/etc/sysctl.d/99-jeekremote-bbr.conf
    mkdir -p /etc/sysctl.d
    cat > "$bbr_config_file" <<'EOF'
# Managed by JeekRemoteManager.
net.core.default_qdisc = fq
net.ipv4.tcp_congestion_control = bbr
EOF
    chmod 0644 "$bbr_config_file"

    sysctl -w net.core.default_qdisc=fq
    sysctl -w net.ipv4.tcp_congestion_control=bbr

    current_qdisc=$(sysctl -n net.core.default_qdisc 2>/dev/null || printf 'unknown')
    current_cc=$(sysctl -n net.ipv4.tcp_congestion_control 2>/dev/null || printf 'unknown')

    info "BBR configuration written to ${bbr_config_file}."
    info "net.core.default_qdisc=${current_qdisc}"
    info "net.ipv4.tcp_congestion_control=${current_cc}"

    if [ "$current_cc" != "bbr" ]; then
        fail "BBR was configured but is not active."
    fi

    info "BBR is enabled."
}

apply_sysctl_best_effort() {
    sysctl_key=$1
    sysctl_value=$2

    if ! sysctl -w "${sysctl_key}=${sysctl_value}" >/dev/null 2>&1; then
        warn "Could not apply sysctl ${sysctl_key}=${sysctl_value} (kernel may restrict it)."
    fi
}

apply_kernel_tuning() {
    if ! command -v sysctl >/dev/null 2>&1; then
        fail "sysctl is not available on this server."
    fi

    mem_total_kb=$(awk '/^MemTotal:/ {print $2; exit}' /proc/meminfo 2>/dev/null || printf '0')
    case "$mem_total_kb" in
        ''|*[!0-9]*)
            mem_total_kb=0
            ;;
    esac

    # Scale TCP socket buffer ceiling safely by RAM (16 MB for >= ~900 MiB RAM, 8 MB below).
    if [ "$mem_total_kb" -ge 921600 ]; then
        tcp_buf_max=16777216
    else
        tcp_buf_max=8388608
    fi

    tuning_config_file=/etc/sysctl.d/99-jeekremote-tuning.conf
    mkdir -p /etc/sysctl.d
    cat > "$tuning_config_file" <<EOF
# Managed by JeekRemoteManager.
vm.swappiness = 10
net.ipv4.tcp_mtu_probing = 1
net.core.somaxconn = 4096
net.ipv4.tcp_max_syn_backlog = 4096
net.ipv4.tcp_syncookies = 1
net.core.rmem_max = ${tcp_buf_max}
net.core.wmem_max = ${tcp_buf_max}
net.ipv4.tcp_rmem = 4096 87380 ${tcp_buf_max}
net.ipv4.tcp_wmem = 4096 65536 ${tcp_buf_max}
EOF
    chmod 0644 "$tuning_config_file"

    apply_sysctl_best_effort vm.swappiness 10
    apply_sysctl_best_effort net.ipv4.tcp_mtu_probing 1
    apply_sysctl_best_effort net.core.somaxconn 4096
    apply_sysctl_best_effort net.ipv4.tcp_max_syn_backlog 4096
    apply_sysctl_best_effort net.ipv4.tcp_syncookies 1
    apply_sysctl_best_effort net.core.rmem_max "$tcp_buf_max"
    apply_sysctl_best_effort net.core.wmem_max "$tcp_buf_max"
    apply_sysctl_best_effort net.ipv4.tcp_rmem "4096 87380 ${tcp_buf_max}"
    apply_sysctl_best_effort net.ipv4.tcp_wmem "4096 65536 ${tcp_buf_max}"

    info "Kernel tuning written to ${tuning_config_file} (tcp_buf_max=${tcp_buf_max})."
    info "vm.swappiness=$(sysctl -n vm.swappiness 2>/dev/null || printf 'unknown')"
    info "net.ipv4.tcp_mtu_probing=$(sysctl -n net.ipv4.tcp_mtu_probing 2>/dev/null || printf 'unknown')"
    info "net.core.somaxconn=$(sysctl -n net.core.somaxconn 2>/dev/null || printf 'unknown')"
    info "net.ipv4.tcp_max_syn_backlog=$(sysctl -n net.ipv4.tcp_max_syn_backlog 2>/dev/null || printf 'unknown')"
    info "net.ipv4.tcp_syncookies=$(sysctl -n net.ipv4.tcp_syncookies 2>/dev/null || printf 'unknown')"
    info "net.core.rmem_max=$(sysctl -n net.core.rmem_max 2>/dev/null || printf 'unknown')"
    info "net.core.wmem_max=$(sysctl -n net.core.wmem_max 2>/dev/null || printf 'unknown')"
}

configure_journald_limit() {
    journald_config_file=/etc/systemd/journald.conf.d/99-jeekremote-limit.conf

    mkdir -p /etc/systemd/journald.conf.d
    cat > "$journald_config_file" <<'EOF'
# Managed by JeekRemoteManager.
[Journal]
SystemMaxUse=200M
RuntimeMaxUse=50M
EOF
    chmod 0644 "$journald_config_file"

    systemctl restart systemd-journald
    if command -v journalctl >/dev/null 2>&1; then
        journalctl --vacuum-size=200M >/dev/null 2>&1 || true
        info "$(journalctl --disk-usage 2>/dev/null | head -n 1)"
    fi

    info "systemd-journald limits written to ${journald_config_file}."
}

service_unit_exists() {
    systemctl cat "$1" >/dev/null 2>&1
}

stop_disable_service() {
    service_name=$1

    if service_unit_exists "$service_name"; then
        systemctl disable --now "$service_name" >/dev/null 2>&1 || true
    fi
}

enable_chrony_time_sync() {
    if ! command -v chronyd >/dev/null 2>&1; then
        install_packages chrony
    fi

    if ! command -v chronyd >/dev/null 2>&1; then
        fail "chrony was installed but chronyd is still unavailable."
    fi

    # Avoid multiple NTP clients fighting over the clock.
    stop_disable_service systemd-timesyncd.service
    stop_disable_service ntp.service
    stop_disable_service ntpd.service
    stop_disable_service openntpd.service

    # Debian/Ubuntu ship chrony.service with chronyd.service as an alias, and
    # systemctl refuses to enable an alias; RHEL-family ships chronyd.service.
    if service_unit_exists chrony.service; then
        chrony_service=chrony.service
    elif service_unit_exists chronyd.service; then
        chrony_service=chronyd.service
    else
        fail "chrony package is present but no chrony/chronyd systemd unit was found."
    fi

    # Resolve any remaining alias to the real unit name before enabling it.
    chrony_unit_id=$(systemctl show -p Id "$chrony_service" 2>/dev/null | sed -n 's/^Id=//p')
    if [ -n "$chrony_unit_id" ]; then
        chrony_service=$chrony_unit_id
    fi

    systemctl enable --now "$chrony_service"

    if ! systemctl is-active --quiet "$chrony_service"; then
        fail "chrony service ${chrony_service} is not active after setup."
    fi

    info "chrony time sync is enabled via ${chrony_service}."
}

try_enable_timesyncd_time_sync() {
    if ! service_unit_exists systemd-timesyncd.service; then
        if [ "$(detect_package_manager)" != "apt" ]; then
            return 1
        fi

        # Soft-install so callers can fall back to chrony if the package is unavailable.
        export DEBIAN_FRONTEND=noninteractive
        apt_update_once
        if ! apt_get install -y systemd-timesyncd; then
            warn "Could not install systemd-timesyncd; will try chrony."
            return 1
        fi
    fi

    if ! service_unit_exists systemd-timesyncd.service; then
        return 1
    fi

    stop_disable_service chronyd.service
    stop_disable_service chrony.service
    stop_disable_service ntp.service
    stop_disable_service ntpd.service
    stop_disable_service openntpd.service

    systemctl enable --now systemd-timesyncd.service

    if ! systemctl is-active --quiet systemd-timesyncd.service; then
        warn "systemd-timesyncd is not active after setup; will try chrony."
        return 1
    fi

    info "systemd-timesyncd time sync is enabled."
    return 0
}

enable_time_sync() {
    # Prefer chrony when already present; otherwise try timesyncd, then install chrony.
    if command -v chronyd >/dev/null 2>&1 \
        || service_unit_exists chronyd.service \
        || service_unit_exists chrony.service; then
        enable_chrony_time_sync
    elif try_enable_timesyncd_time_sync; then
        :
    else
        package_manager=$(detect_package_manager)
        case "$package_manager" in
            apt|dnf|yum)
                enable_chrony_time_sync
                ;;
            *)
                fail "No supported NTP client could be installed for automatic time synchronization."
                ;;
        esac
    fi

    if command -v timedatectl >/dev/null 2>&1; then
        timedatectl set-ntp true 2>/dev/null || true
        ntp_state=$(timedatectl show -p NTP --value 2>/dev/null || printf 'unknown')
        sync_state=$(timedatectl show -p NTPSynchronized --value 2>/dev/null || printf 'unknown')
        info "timedatectl NTP=${ntp_state}, NTPSynchronized=${sync_state}"
        info "Current system time: $(date -u '+%Y-%m-%d %H:%M:%S UTC')"
    else
        info "Current system time: $(date -u '+%Y-%m-%d %H:%M:%S UTC')"
    fi

    info "Automatic time synchronization is configured."
}

enable_apt_auto_updates() {
    install_packages unattended-upgrades

    mkdir -p /etc/apt/apt.conf.d
    cat > /etc/apt/apt.conf.d/20auto-upgrades <<'EOF'
APT::Periodic::Update-Package-Lists "1";
APT::Periodic::Unattended-Upgrade "1";
EOF

    systemctl enable --now unattended-upgrades >/dev/null 2>&1 || true
    systemctl enable --now apt-daily.timer >/dev/null 2>&1 || true
    systemctl enable --now apt-daily-upgrade.timer >/dev/null 2>&1 || true

    info "Automatic security updates are enabled with unattended-upgrades."
}

enable_dnf_auto_updates() {
    install_packages dnf-automatic

    if [ -f /etc/dnf/automatic.conf ]; then
        set_or_append_key_value /etc/dnf/automatic.conf upgrade_type security
        set_or_append_key_value /etc/dnf/automatic.conf download_updates yes
        set_or_append_key_value /etc/dnf/automatic.conf apply_updates yes
    fi

    systemctl enable --now dnf-automatic.timer

    info "Automatic security updates are enabled with dnf-automatic."
}

enable_yum_auto_updates() {
    install_packages yum-cron

    if [ -f /etc/yum/yum-cron.conf ]; then
        set_or_append_key_value /etc/yum/yum-cron.conf update_cmd security
        set_or_append_key_value /etc/yum/yum-cron.conf apply_updates yes
    fi

    systemctl enable --now yum-cron

    info "Automatic security updates are enabled with yum-cron."
}

enable_auto_updates() {
    package_manager=$(detect_package_manager)
    case "$package_manager" in
        apt)
            enable_apt_auto_updates
            ;;
        dnf)
            enable_dnf_auto_updates
            ;;
        yum)
            enable_yum_auto_updates
            ;;
        *)
            warn "Unsupported package manager; automatic updates were not configured."
            ;;
    esac
}

run_apt_autoremove() {
    if [ "$(detect_package_manager)" != "apt" ]; then
        warn "apt autoremove is only supported on apt-based systems; skipping."
        return 0
    fi

    # This feature owns the one-shot autoremove below; the policy file only tells an
    # already-present unattended-upgrades to clean orphans on its own future runs. Do
    # not pull the package in for it -- that would override an explicit
    # ENABLE_AUTO_UPDATES=false. apt.conf.d is read at run time, so writing the file
    # before the package exists is harmless and stays correct if it arrives later.
    mkdir -p /etc/apt/apt.conf.d
    cat > /etc/apt/apt.conf.d/52unattended-upgrades-jeekremote-autoremove <<'EOF'
// Managed by JeekRemoteManager.
Unattended-Upgrade::Remove-Unused-Dependencies "true";
Unattended-Upgrade::Remove-New-Unused-Dependencies "true";
EOF

    if command -v unattended-upgrade >/dev/null 2>&1 || is_enabled "$ENABLE_AUTO_UPDATES"; then
        info "unattended-upgrades is configured to remove unused dependencies."
    else
        warn "unattended-upgrades is not installed and ENABLE_AUTO_UPDATES=false; the autoremove policy stays inert until it is installed."
    fi

    if [ -e /var/run/reboot-required ] || [ -e /run/reboot-required ]; then
        warn "A reboot is required; skipping immediate apt autoremove to keep rollback kernels available."
        return 0
    fi

    apt_get autoremove -y
    info "apt autoremove completed."
}

install_command_color_bash_hook() {
    bashrc_path=$1
    hook_start='# >>> JeekRemoteManager command colors >>>'
    hook_end='# <<< JeekRemoteManager command colors <<<'

    if [ -e "$bashrc_path" ] && [ ! -f "$bashrc_path" ]; then
        warn "Cannot install command color hook because ${bashrc_path} is not a regular file."
        return 0
    fi

    if grep -Fqx "$hook_start" "$bashrc_path" 2>/dev/null; then
        return 0
    fi

    if ! {
        printf '\n%s\n' "$hook_start"
        printf '%s\n' 'if [ -r /etc/profile.d/jeekremote-command-colors.sh ]; then'
        printf '%s\n' '    . /etc/profile.d/jeekremote-command-colors.sh'
        printf '%s\n' 'fi'
        printf '%s\n' "$hook_end"
    } >> "$bashrc_path"; then
        warn "Could not install command color hook in ${bashrc_path}."
    fi
}

enable_command_colors() {
    mkdir -p /etc/profile.d
    cat > /etc/profile.d/jeekremote-command-colors.sh <<'EOF'
# Managed by JeekRemoteManager.

case "$-" in
    *i*)
        ;;
    *)
        return 0 2>/dev/null || exit 0
        ;;
esac

if [ ! -t 1 ]; then
    return 0 2>/dev/null || exit 0
fi

if command -v dircolors >/dev/null 2>&1; then
    eval "$(dircolors -b 2>/dev/null)" || true
fi

if command -v ls >/dev/null 2>&1 && ls --color=auto -d . >/dev/null 2>&1; then
    alias ls='ls --color=auto'
    alias ll='ls -alF --color=auto'
    alias la='ls -A --color=auto'
    alias l='ls -CF --color=auto'
fi

if command -v grep >/dev/null 2>&1 && { grep --color=auto -q '' /dev/null >/dev/null 2>&1 || [ "$?" -eq 1 ]; }; then
    alias grep='grep --color=auto'
fi

if [ "${LESS+x}" != x ]; then
    export LESS='-R'
fi

if [ "$(id -u 2>/dev/null || printf '1')" = "0" ]; then
    prompt_user_color='31'
    prompt_zsh_color='red'
    prompt_sigil='#'
else
    prompt_user_color='32'
    prompt_zsh_color='green'
    prompt_sigil='$'
fi

if [ -n "${BASH_VERSION:-}" ]; then
    PS1='\[\033[1;'"${prompt_user_color}"'m\]\u\[\033[0m\]@\[\033[1;36m\]\h\[\033[0m\]:\[\033[1;34m\]\w\[\033[0m\] \[\033[1;33m\]\$ \[\033[0m\]'
elif [ -n "${ZSH_VERSION:-}" ]; then
    PS1="%F{${prompt_zsh_color}}%B%n%b%f@%F{cyan}%B%m%b%f:%F{blue}%B%~%b%f %F{yellow}%B%#%b%f "
else
    prompt_escape=$(printf '\033')
    prompt_user=$(id -un 2>/dev/null || printf 'user')
    prompt_host=$(hostname -s 2>/dev/null || hostname 2>/dev/null || printf 'host')
    PS1="${prompt_escape}[1;${prompt_user_color}m${prompt_user}${prompt_escape}[0m@${prompt_escape}[1;36m${prompt_host}${prompt_escape}[0m ${prompt_escape}[1;33m${prompt_sigil} ${prompt_escape}[0m"
fi
export PS1
EOF
    chmod 0644 /etc/profile.d/jeekremote-command-colors.sh

    root_home=$(getent passwd 0 2>/dev/null | awk -F: 'NR == 1 { print $6 }')
    if [ -z "$root_home" ]; then
        root_home=/root
    fi
    install_command_color_bash_hook "${root_home}/.bashrc"

    if [ -n "${JEEKREMOTE_CURRENT_SHELL_HOOK:-}" ]; then
        {
            printf '%s\n' "if [ -r /etc/profile.d/jeekremote-command-colors.sh ]; then"
            printf '%s\n' "    . /etc/profile.d/jeekremote-command-colors.sh >/dev/null 2>&1 || true"
            printf '%s\n' "fi"
        } >> "$JEEKREMOTE_CURRENT_SHELL_HOOK" 2>/dev/null || true
    fi
    info "Command color profile is installed at /etc/profile.d/jeekremote-command-colors.sh."
}

ssh_port=$(detect_ssh_port)
info "Detected SSH port: ${ssh_port}"

if is_enabled "$ENABLE_FIREWALL"; then
    configure_firewall "$ssh_port"
    feature_done "Firewall"
else
    info "Firewall setup skipped by ENABLE_FIREWALL=false."
    feature_skipped "Firewall"
fi

if is_enabled "$ENABLE_FAIL2BAN"; then
    ensure_fail2ban "$ssh_port"
    feature_done "fail2ban"
else
    info "fail2ban setup skipped by ENABLE_FAIL2BAN=false."
    feature_skipped "fail2ban"
fi

if is_enabled "$ENABLE_BBR"; then
    enable_bbr
    feature_done "BBR"
else
    info "BBR setup skipped by ENABLE_BBR=false."
    feature_skipped "BBR"
fi

if is_enabled "$ENABLE_KERNEL_TUNING"; then
    apply_kernel_tuning
    feature_done "Kernel tuning"
else
    info "Kernel tuning skipped by ENABLE_KERNEL_TUNING=false."
    feature_skipped "Kernel tuning"
fi

if is_enabled "$ENABLE_JOURNALD_LIMIT"; then
    configure_journald_limit
    feature_done "Journald limit"
else
    info "Journald limit skipped by ENABLE_JOURNALD_LIMIT=false."
    feature_skipped "Journald limit"
fi

if is_enabled "$ENABLE_TIME_SYNC"; then
    enable_time_sync
    feature_done "Time sync"
else
    info "Time sync setup skipped by ENABLE_TIME_SYNC=false."
    feature_skipped "Time sync"
fi

if is_enabled "$ENABLE_APT_AUTOREMOVE"; then
    run_apt_autoremove
    feature_done "apt autoremove"
else
    info "apt autoremove skipped by ENABLE_APT_AUTOREMOVE=false."
    feature_skipped "apt autoremove"
fi

if is_enabled "$ENABLE_COMMAND_COLORS"; then
    enable_command_colors
    feature_done "Command colors"
else
    info "Command color setup skipped by ENABLE_COMMAND_COLORS=false."
    feature_skipped "Command colors"
fi

# Enabling apt-daily-upgrade.timer with --now can fire an unattended-upgrade run
# immediately (the unit is Persistent=true), and that run holds the dpkg lock. Keep
# this step last so the apt-based steps above never wait on a job this script started.
if is_enabled "$ENABLE_AUTO_UPDATES"; then
    enable_auto_updates
    feature_done "Automatic security updates"
else
    info "Automatic updates setup skipped by ENABLE_AUTO_UPDATES=false."
    feature_skipped "Automatic security updates"
fi

info "Basic server optimization setup completed."
