using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using JeekRemoteManager.Services;
using JeekTools;

namespace JeekRemoteManager.Tests;

public sealed class DebugMcpContractTests
{
    [Fact]
    public async Task Debug_tools_preserve_existing_names_and_match_registered_handlers()
    {
        // A handler and its schema could disappear together. Keep a compatibility floor.
        string[] required = [
            "about_dialog_probe", "agent_application_link_check", "agent_cli_locate_check",
            "agent_cli_mcp_config_check", "agent_config_override_check", "agent_desktop_launch_check",
            "agent_discovery_cache_check", "agent_project_link_check", "ai_cli_ctrl_c_check",
            "ai_panel_auto_open_check", "ai_panel_compact_layout_check", "ai_panel_lifecycle_check",
            "ai_render_probe", "ai_runtime_snapshot", "auto_update_mirror_check", "auto_update_stage_check",
            "background_port_forward_check", "background_port_forward_manager_check",
            "background_port_forward_snapshot", "bastion_channel_limit_check", "bastion_login_template_check",
            "bastion_pool_lease_check", "bastion_reuse_landing_check", "bastion_template_preset_check",
            "bastion_tray_lifecycle_check", "builtin_scripts_snapshot", "button_content_alignment_check",
            "connection_editor_switch_check", "connection_external_change_check", "connection_tree_load_check",
            "connection_tree_read_cache_check", "connection_tree_reload_order_check",
            "connection_tree_rename_check", "connection_tree_virtualization_check",
            "connection_write_watcher_check", "conpty_environment_check", "conpty_teardown_race_check",
            "describe", "editor_reload_focus_check", "file_browser_download_check",
            "file_browser_session_lifecycle_check", "gamebuddy_open_check", "global_agent_check", "host_key_trust_check",
            "jump_host_editor_check", "login_command_completion_check", "login_command_flow_check",
            "login_command_variable_check", "login_menu_select_check", "login_menu_select_probe",
            "mcp_adapter_offline_check", "mcp_concurrency_check", "mcp_reconnect_check", "mcp_transport_check",
            "monitor_suspend_check", "multi_connection_editor_check", "password_ime_check",
            "private_key_file_drop_check", "product_mcp_check", "read_logs", "screenshot",
            "script_completion_order_check", "scrollbar_policy_check", "settings_dialog_layout_check",
            "settings_terminal_preview_check", "sftp_host_key_check", "sftp_retry_policy_check",
            "ssh_auth_prompt_check", "ssh_jump_chain_check", "ssh_jump_forward_check", "ssh_mfa_check",
            "ssh_mfa_code_check", "ssh_mfa_input_check", "ssh_mfa_pool_check", "ssh_mfa_qr_check",
            "ssh_port_forward_validate", "startup_timing_snapshot", "t3code_open_check",
            "terminal_appearance_check", "terminal_bulk_close_check", "terminal_connection_actions_check",
            "terminal_encoding_check", "terminal_find_check", "terminal_font_sync_check",
            "terminal_output_backpressure_check", "terminal_output_coalescing_check",
            "terminal_session_log_check", "terminal_tab_focus_check", "terminal_tab_lifecycle_check",
            "sidebar_tabs_check", "terminal_tab_pagination_check", "terminal_tab_side_close_check", "terminal_tab_title_check",
            "terminal_unresponsive_channel_check", "ui_design_audit_check", "visual_tree", "vnc_launch_check",
            "window_close_reason_check", "window_position_check", "wsl_editor_selection_check",
            "zmodem_detector_latency_check", "zmodem_subpacket_limit_check"
        ];
        var tools = DebugMcpContract.BuildToolList();
        var names = tools.Select(t => t!["name"]!.GetValue<string>()).ToArray();
        Assert.Distinct(names);
        Assert.Empty(required.Except(names));
        Assert.Empty(names.Intersect(["agent_endpoint_check", "get_value", "set_value", "invoke", "list_members"]));
        var menu = tools.Single(t => t!["name"]!.GetValue<string>() == "login_menu_select_probe");
        Assert.Contains("switch", menu!["inputSchema"]!["properties"]!["scenario"]!["description"]!.GetValue<string>());

        // Without a ToolListProvider the host lists the actual handler dictionary.
        var pipe = $"Jrm.Debug.Contract.{Guid.NewGuid():N}";
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "test-debug", ServerTitle = "Test Debug", PipeName = pipe, DefaultPort = 0
        });
        DebugMcpServer.RegisterTools(host);
        host.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeout.Token);
            const string request = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
            await client.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), timeout.Token);
            using var reader = new StreamReader(client, Encoding.UTF8);
            var response = JsonNode.Parse((await reader.ReadLineAsync(timeout.Token))!);
            var registered = response!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>());
            Assert.Equal(names.Order(), registered.Order());
        }
        finally
        {
            host.Stop();
        }
    }
}
