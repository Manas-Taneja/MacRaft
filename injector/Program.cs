using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: CoopInjector <input Assembly-CSharp.dll> <output.dll> <CoopMod.dll> [GameType.GameMethod:CoopType.CoopMethod ...] [searchdir ...]");
            return 1;
        }

        string input = args[0];
        string output = args[1];
        string coopPath = args[2];

        var targets = new List<string>();
        var searchDirs = new List<string>();
        for (int i = 3; i < args.Length; i++)
        {
            if (Directory.Exists(args[i]))
            {
                searchDirs.Add(args[i]);
            }
            else
            {
                targets.Add(args[i]);
            }
        }
        if (targets.Count == 0)
        {
            targets.Add("GameManager.Awake:CoopMod.Bootstrap.Init");
        }

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(input)));
        foreach (var d in searchDirs)
        {
            resolver.AddSearchDirectory(d);
        }

        var readerParams = new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = false };
        var target = AssemblyDefinition.ReadAssembly(input, readerParams);
        var coop = AssemblyDefinition.ReadAssembly(coopPath, new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = false });

        // Reuse an existing CoopMod reference if present, otherwise add one.
        var asmRef = target.MainModule.AssemblyReferences.FirstOrDefault(r => r.Name == "CoopMod");
        if (asmRef == null)
        {
            asmRef = new AssemblyNameReference("CoopMod", coop.Name.Version);
            target.MainModule.AssemblyReferences.Add(asmRef);
        }

        foreach (var spec in targets)
        {
            int colon = spec.IndexOf(':');
            if (colon <= 0)
            {
                Console.Error.WriteLine("bad target (expected GameType.GameMethod:CoopType.CoopMethod): " + spec);
                return 4;
            }
            string gameSpec = spec.Substring(0, colon);
            string coopSpec = spec.Substring(colon + 1);

            var gameMethod = ResolveMethod(target.MainModule, gameSpec, -1);
            if (gameMethod == null)
            {
                Console.Error.WriteLine("game method not found: " + gameSpec);
                return 5;
            }
            if (gameMethod.Body == null)
            {
                Console.Error.WriteLine("game method has no body: " + gameSpec);
                return 6;
            }

            var coopMethod = ResolveMethod(coop.MainModule, coopSpec, -1);
            if (coopMethod == null)
            {
                Console.Error.WriteLine("coop method not found: " + coopSpec);
                return 7;
            }

            // Hook signature: () or (GameType self, <game params...>) for instance methods,
            // (<game params...>) for static ones. Arguments are forwarded in order.
            int hookArgs = coopMethod.Parameters.Count;
            var argTypes = new List<TypeReference>();
            if (gameMethod.HasThis) argTypes.Add(gameMethod.DeclaringType);
            foreach (var p in gameMethod.Parameters) argTypes.Add(p.ParameterType);
            if (hookArgs > argTypes.Count)
            {
                Console.Error.WriteLine("hook has more params than the game method provides: " + spec);
                return 8;
            }
            var methodRef = MakeMethodRef(target.MainModule, asmRef, coopSpec);
            for (int a = 0; a < hookArgs; a++)
                methodRef.Parameters.Add(new ParameterDefinition(argTypes[a]));
            var il = gameMethod.Body.GetILProcessor();
            var first = gameMethod.Body.Instructions[0];
            for (int a = 0; a < hookArgs; a++)
                il.InsertBefore(first, il.Create(OpCodes.Ldarg, gameMethod.Body.ThisParameter != null && gameMethod.HasThis && a == 0 ? gameMethod.Body.ThisParameter : gameMethod.Parameters[gameMethod.HasThis ? a - 1 : a]));
            il.InsertBefore(first, il.Create(OpCodes.Call, methodRef));
            Console.WriteLine("injected " + coopSpec + "(" + hookArgs + " args) into " + gameSpec);
        }

        target.Write(output, new WriterParameters { WriteSymbols = false });
        Console.WriteLine("wrote " + output);
        return 0;
    }

    private static MethodDefinition ResolveMethod(ModuleDefinition module, string spec, int paramCount)
    {
        int dot = spec.LastIndexOf('.');
        if (dot <= 0)
        {
            return null;
        }
        string typeName = spec.Substring(0, dot);
        string methodName = spec.Substring(dot + 1);
        var type = module.GetType(typeName);
        if (type == null)
        {
            return null;
        }
        var all = type.Methods.Where(m => m.Name == methodName).ToList();
        if (all.Count > 1) Console.Error.WriteLine("warning: " + spec + " is overloaded; using the first");
        return all.FirstOrDefault(m => paramCount < 0 || m.Parameters.Count == paramCount);
    }

    private static MethodReference MakeMethodRef(ModuleDefinition targetModule, AssemblyNameReference asmRef, string coopSpec)
    {
        int dot = coopSpec.LastIndexOf('.');
        string typeName = coopSpec.Substring(0, dot);
        string methodName = coopSpec.Substring(dot + 1);
        int nsDot = typeName.LastIndexOf('.');
        string ns = nsDot > 0 ? typeName.Substring(0, nsDot) : string.Empty;
        string name = nsDot > 0 ? typeName.Substring(nsDot + 1) : typeName;

        var typeRef = new TypeReference(ns, name, targetModule, asmRef);
        var methodRef = new MethodReference(methodName, targetModule.TypeSystem.Void, typeRef)
        {
            HasThis = false
        };
        return methodRef;
    }
}
