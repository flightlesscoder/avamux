using Avamux.Plugins;
using static Avamux.Plugins.Mcp.Packs.ToolKit;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>
/// AI Workloads for models: what is running (model servers, agents, queue jobs), their logs, the profiles and model
/// files avamux knows, GPU memory, and starting or stopping a server. Each tool runs the `ai workloads` command of the
/// same name, so it does exactly what the command line and the AI Workloads page do.
/// </summary>
internal static class WorkloadsPack
{
    public static AiToolPack Create(IPluginContext context) => new()
    {
        Id = "workloads", Name = "Workloads", Category = AiToolCategories.Workloads,
        Description = "AI Workloads: what is running, logs, profiles, model files, GPU memory; start and stop model servers.",
        Tools =
        [
            new AiTool
            {
                Name = "workloads",
                Description = "List the AI workloads running now (model servers, agents, queue jobs, avamux's AI tasks, containers), each with its id, state and what it holds. all=true also lists stopped and finished ones.",
                Snippet = "List AI workloads (model servers, agents, jobs)",
                InputSchema = Schema(("all", "boolean", "Also stopped and finished ones.", false), ("source", "string", "Only one source (local, avamux, containers …).", false)),
                Run = call => Command(context, call, "ai workloads list", Args(call.Input, "all", "source")),
            },
            new AiTool
            {
                Name = "workload_info",
                Description = "Everything about one AI workload: its state, model, port, memory, and the actions it offers.",
                InputSchema = Schema(("workload", "string", "Its id from workloads (or its name).", true)),
                Run = call => Command(context, call, "ai workloads show", Args(call.Input, "workload")),
            },
            new AiTool
            {
                Name = "workload_logs",
                Description = "The end of an AI workload's log or output (a model server's log, an AI run's thinking and reply).",
                InputSchema = Schema(("workload", "string", "Its id from workloads (or its name).", true), ("lines", "number", "How many lines (default 200).", false)),
                Run = call => Command(context, call, "ai workloads logs", Args(call.Input, "workload", "lines"), keepEnd: true),
            },
            new AiTool
            {
                Name = "model_profiles",
                Description = "The model server profiles avamux can start (llama.cpp servers, start scripts, commands, RPC servers, APIs), with their ports, contexts and models.",
                Snippet = "List the model server profiles avamux can start",
                InputSchema = Schema(("all", "boolean", "Also hidden ones.", false)),
                Run = call => Command(context, call, "ai workloads profiles", Args(call.Input, "all")),
            },
            new AiTool
            {
                Name = "model_files",
                Description = "The model files on disk (GGUF ones with what their header says: architecture, size, quantization, context), and which profiles use each.",
                InputSchema = Schema(("folder", "string", "Only this folder (default: the model folders).", false), ("projectors", "boolean", "Also vision/audio projectors (mmproj).", false)),
                Run = call => Command(context, call, "ai workloads models", Args(call.Input, "folder", "projectors")),
            },
            new AiTool
            {
                Name = "gpu_memory",
                Description = "GPU memory: used and free on each GPU, and how much each process holds.",
                InputSchema = Schema(),
                Run = call => Command(context, call, "ai workloads gpu", []),
            },
            new AiTool
            {
                Name = "workload_check",
                Description = "What starting a profile would stop (what shares its port or GPU group), what is busy, and what else holds the GPU. Changes nothing: use it before workload_start.",
                InputSchema = Schema(("profile", "string", "A profile's id or name (see model_profiles).", true)),
                Run = call => Command(context, call, "ai workloads check", Args(call.Input, "profile")),
            },
            new AiTool
            {
                Name = "workload_start",
                Description = "Start a model server profile and wait until it answers. What shares its port or GPU group is stopped first (a swap), unless it is answering a request (then it refuses unless force is true).",
                Snippet = "Start (or swap to) a model server profile",
                InputSchema = Schema(("profile", "string", "A profile's id or name (see model_profiles).", true), ("ctx", "number", "Context size for this start (optional).", false),
                    ("force", "boolean", "Swap even when what is running is answering a request.", false)),
                Risk = AiToolRisk.Admin,
                Run = call => Command(context, call, "ai workloads start", Args(call.Input, "profile", "ctx", "force")),
            },
            new AiTool
            {
                Name = "workload_stop",
                Description = "Stop an AI workload (a model server, an agent, a queue job, a task) the way its source does it.",
                InputSchema = Schema(("workload", "string", "Its id from workloads (or its name).", true)),
                Risk = AiToolRisk.Admin,
                Run = call => Command(context, call, "ai workloads stop", Args(call.Input, "workload")),
            },
        ],
    };
}
