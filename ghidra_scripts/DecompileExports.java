// Ghidra headless script: decompile selected exported functions.
import ghidra.app.script.GhidraScript;
import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionManager;
import ghidra.util.task.ConsoleTaskMonitor;

public class DecompileExports extends GhidraScript {
    @Override
    public void run() throws Exception {
        String[] targets = {
            "doEvals", "doEvalsSleep", "initHooks", "fixString",
            "setFontSizeOff", "pyEvalGetStack", "V2Link", "V2LinkHookSTDCALL",
            "DllMain"
        };
        DecompInterface decomp = new DecompInterface();
        decomp.openProgram(currentProgram);
        FunctionManager fm = currentProgram.getFunctionManager();
        ConsoleTaskMonitor monitor = new ConsoleTaskMonitor();
        for (Function f : fm.getFunctions(true)) {
            for (String t : targets) {
                if (f.getName().equals(t) || f.getName().startsWith(t + "@")) {
                    println("==== " + f.getName() + " @ " + f.getEntryPoint() + " ====");
                    try {
                        DecompileResults res = decomp.decompileFunction(f, 90, monitor);
                        if (res != null && res.getDecompiledFunction() != null) {
                            println(res.getDecompiledFunction().getC());
                        } else {
                            println("(decompile failed)");
                        }
                    } catch (Exception e) {
                        println("(error: " + e.getMessage() + ")");
                    }
                }
            }
        }
    }
}
