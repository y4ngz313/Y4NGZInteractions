using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;
using Y4NGZInteractions.InteractionAnimationApi.Networking;

namespace Y4NGZInteractions.Tests
{
    /// <summary>
    /// Permanent compiled-IL and packaging multiplayer static guardrails for Y4NGZInteractions.
    /// </summary>
    public sealed class MultiplayerGuardrailsTests
    {
        private const string NetworkSyncTypeName =
            "Y4NGZInteractions.InteractionAnimationApi.Networking.LCInteractionNetworkSync";
        private const string DisconnectPatchTypeName =
            "Y4NGZInteractions.InteractionAnimationApi.Networking.InteractionNetworkSyncDisconnectPatch";

        private static readonly HashSet<string> ApprovedActualClientIdResolvers = new HashSet<string>(StringComparer.Ordinal)
        {
            NetworkSyncTypeName + "::TryGetPlayerClientId",
        };

        private static readonly HashSet<string> BareBoolLatchFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "_registered",
            "registered",
            "_isRegistered",
            "isRegistered",
            "_handlersRegistered",
            "handlersRegistered",
            "_handlerRegistered",
            "handlerRegistered",
        };

        [Fact]
        public void ZeroLethalBundleFilesInRepoOrCsprojFiles()
        {
            string repoRoot = FindRepoRoot();
            var violations = new List<string>();

            foreach (string file in EnumerateRepoFiles(repoRoot))
            {
                if (file.EndsWith(".lethalbundle", StringComparison.OrdinalIgnoreCase))
                    violations.Add("repo payload: " + Path.GetRelativePath(repoRoot, file));
            }

            string srcDir = Path.Combine(repoRoot, "src");
            Assert.True(Directory.Exists(srcDir), $"Expected src directory at '{srcDir}'.");
            string[] csprojFiles = Directory.GetFiles(srcDir, "*.csproj", SearchOption.AllDirectories);
            Assert.NotEmpty(csprojFiles);

            foreach (string csproj in csprojFiles)
            {
                string content = File.ReadAllText(csproj);
                if (content.IndexOf(".lethalbundle", StringComparison.OrdinalIgnoreCase) >= 0)
                    violations.Add("csproj reference: " + Path.GetRelativePath(repoRoot, csproj));
            }

            Assert.True(
                violations.Count == 0,
                "Forbidden *.lethalbundle file or csproj reference detected:\n - " + string.Join("\n - ", violations));
        }

        [Fact]
        public void ZeroRawPlayerControllerActualClientIdReadsOutsideTryGetPlayerClientId()
        {
            string dllPath = ResolveInteractionsAssemblyPath();
            var violations = new List<string>();
            bool verifiedOwnerClientIdInResolver = false;

            using FileStream stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            MetadataReader mr = peReader.GetMetadataReader();

            foreach (TypeDefinitionHandle typeHandle in mr.TypeDefinitions)
            {
                TypeDefinition typeDef = mr.GetTypeDefinition(typeHandle);
                string typeName = IlInspector.GetFullTypeName(mr, typeHandle);

                foreach (MethodDefinitionHandle methodHandle in typeDef.GetMethods())
                {
                    MethodDefinition methodDef = mr.GetMethodDefinition(methodHandle);
                    if (methodDef.RelativeVirtualAddress == 0)
                        continue;

                    string methodName = mr.GetString(methodDef.Name);
                    string methodId = $"{typeName}::{methodName}";
                    List<IlInstruction> instructions = IlInspector.DecodeMethodBody(peReader, methodDef);

                    foreach (IlInstruction instr in instructions)
                    {
                        if (instr.OpCode == OpCodes.Ldfld || instr.OpCode == OpCodes.Ldflda)
                        {
                            ResolvedMember field = IlInspector.ResolveMember(mr, instr.Operand);
                            if (field.Name == "actualClientId" &&
                                (field.DeclaringType == "GameNetcodeStuff.PlayerControllerB" || field.DeclaringType == "PlayerControllerB"))
                            {
                                if (!ApprovedActualClientIdResolvers.Contains(methodId))
                                {
                                    violations.Add($"{methodId} (IL_{instr.Offset:X4}: {instr.OpCode.Name} {field.DeclaringType}::{field.Name})");
                                }
                            }
                        }
                        else if ((instr.OpCode == OpCodes.Call || instr.OpCode == OpCodes.Callvirt) &&
                                 methodId == NetworkSyncTypeName + "::TryGetPlayerClientId")
                        {
                            ResolvedMember call = IlInspector.ResolveMember(mr, instr.Operand);
                            if (call.Name == "get_OwnerClientId")
                                verifiedOwnerClientIdInResolver = true;
                        }
                    }
                }
            }

            Assert.True(
                violations.Count == 0,
                "Raw PlayerControllerB.actualClientId IL reads found outside LCInteractionNetworkSync.TryGetPlayerClientId:\n - " +
                string.Join("\n - ", violations));

            Assert.True(
                verifiedOwnerClientIdInResolver,
                "Expected LCInteractionNetworkSync.TryGetPlayerClientId to read OwnerClientId in compiled IL.");
        }

        [Fact]
        public void LCInteractionNetworkSync_HandlerLatchAndLifecycleInvariantsHoldInCompiledIl()
        {
            string dllPath = ResolveInteractionsAssemblyPath();

            using FileStream stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            MetadataReader mr = peReader.GetMetadataReader();

            // 1. Verify LCInteractionNetworkSync holds CustomMessagingManager (and zero NetworkManager fields)
            //    and no type calling RegisterNamedMessageHandler caches NetworkManager or a bare static bool latch.
            TypeDefinitionHandle syncTypeHandle = FindTypeDefinition(mr, NetworkSyncTypeName);
            Assert.False(syncTypeHandle.IsNil, $"Type '{NetworkSyncTypeName}' not found in '{dllPath}'.");
            TypeDefinition syncTypeDef = mr.GetTypeDefinition(syncTypeHandle);

            var syncNetworkManagerFields = new List<string>();
            var syncCustomMessagingFields = new List<string>();
            foreach (FieldDefinitionHandle fieldHandle in syncTypeDef.GetFields())
            {
                FieldDefinition fieldDef = mr.GetFieldDefinition(fieldHandle);
                string fieldName = mr.GetString(fieldDef.Name);
                string fieldType = fieldDef.DecodeSignature(IlInspector.TypeProvider, null);

                if (fieldType == "Unity.Netcode.NetworkManager")
                    syncNetworkManagerFields.Add(fieldName);
                else if (fieldType == "Unity.Netcode.CustomMessagingManager")
                    syncCustomMessagingFields.Add(fieldName);
            }

            Assert.True(
                syncNetworkManagerFields.Count == 0,
                $"LCInteractionNetworkSync must not hold a NetworkManager latch field, found: {string.Join(", ", syncNetworkManagerFields)}");
            Assert.True(
                syncCustomMessagingFields.Count > 0,
                "LCInteractionNetworkSync must hold a CustomMessagingManager latch field.");

            var latchViolations = new List<string>();
            bool sawRegisterCallOnNetworkSync = false;

            foreach (TypeDefinitionHandle typeHandle in mr.TypeDefinitions)
            {
                TypeDefinition typeDef = mr.GetTypeDefinition(typeHandle);
                foreach (MethodDefinitionHandle methodHandle in typeDef.GetMethods())
                {
                    MethodDefinition methodDef = mr.GetMethodDefinition(methodHandle);
                    if (methodDef.RelativeVirtualAddress == 0)
                        continue;

                    List<IlInstruction> instructions = IlInspector.DecodeMethodBody(peReader, methodDef);
                    int firstRegisterIdx = FindFirstRegisterNamedMessageHandlerIndex(mr, instructions);
                    if (firstRegisterIdx < 0)
                        continue;

                    TypeDefinitionHandle ownerHandle = IlInspector.UnwrapCompilerGeneratedOwner(mr, typeHandle);
                    TypeDefinition ownerDef = mr.GetTypeDefinition(ownerHandle);
                    string ownerTypeName = IlInspector.GetFullTypeName(mr, ownerHandle);
                    if (ownerTypeName == NetworkSyncTypeName)
                        sawRegisterCallOnNetworkSync = true;

                    bool hasCmmField = false;
                    var nmFields = new List<string>();
                    var staticBoolFields = new HashSet<string>(StringComparer.Ordinal);

                    foreach (FieldDefinitionHandle fh in ownerDef.GetFields())
                    {
                        FieldDefinition fd = mr.GetFieldDefinition(fh);
                        string fn = mr.GetString(fd.Name);
                        string ft = fd.DecodeSignature(IlInspector.TypeProvider, null);
                        bool isStatic = (fd.Attributes & FieldAttributes.Static) != 0;

                        if (ft == "Unity.Netcode.CustomMessagingManager")
                            hasCmmField = true;
                        else if (ft == "Unity.Netcode.NetworkManager")
                            nmFields.Add(fn);
                        else if (isStatic && ft == "System.Boolean")
                            staticBoolFields.Add(fn);
                    }

                    if (nmFields.Count > 0 && !hasCmmField)
                    {
                        latchViolations.Add(
                            $"{ownerTypeName} calls RegisterNamedMessageHandler with NetworkManager field(s) [{string.Join(", ", nmFields)}] and no CustomMessagingManager field.");
                    }

                    foreach (string nmField in nmFields)
                    {
                        if (nmField.IndexOf("register", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            nmField.IndexOf("handler", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            latchViolations.Add($"{ownerTypeName}::{nmField} appears to be a NetworkManager-cached handler latch.");
                        }
                    }

                    if (!hasCmmField)
                    {
                        foreach (string boolField in staticBoolFields)
                        {
                            if (BareBoolLatchFieldNames.Contains(boolField))
                            {
                                latchViolations.Add(
                                    $"{ownerTypeName}::{boolField} is a bare static bool registration latch beside RegisterNamedMessageHandler.");
                            }
                        }
                    }
                }
            }

            Assert.True(sawRegisterCallOnNetworkSync, "Expected LCInteractionNetworkSync to call CustomMessagingManager.RegisterNamedMessageHandler.");
            Assert.True(
                latchViolations.Count == 0,
                "Unsafe messaging handler latch violation(s):\n - " + string.Join("\n - ", latchViolations));

            // 2. Verify InteractionNetworkSyncDisconnectPatch targets GameNetworkManager.Disconnect and calls LCInteractionNetworkSync.Reset().
            TypeDefinitionHandle patchTypeHandle = FindTypeDefinition(mr, DisconnectPatchTypeName);
            Assert.False(patchTypeHandle.IsNil, $"Type '{DisconnectPatchTypeName}' not found in '{dllPath}'.");
            TypeDefinition patchTypeDef = mr.GetTypeDefinition(patchTypeHandle);

            bool targetsGameNetworkManager = false;
            bool targetsDisconnectMethod = false;
            CollectHarmonyPatchTargets(mr, patchTypeDef.GetCustomAttributes(), ref targetsGameNetworkManager, ref targetsDisconnectMethod);

            bool disconnectPatchCallsReset = false;
            foreach (MethodDefinitionHandle mh in patchTypeDef.GetMethods())
            {
                MethodDefinition md = mr.GetMethodDefinition(mh);
                if (md.RelativeVirtualAddress == 0)
                    continue;

                CollectHarmonyPatchTargets(mr, md.GetCustomAttributes(), ref targetsGameNetworkManager, ref targetsDisconnectMethod);

                bool isHarmonyHandler = HasAnyHarmonyHookAttribute(mr, md.GetCustomAttributes());
                if (!isHarmonyHandler)
                    continue;

                List<IlInstruction> patchIl = IlInspector.DecodeMethodBody(peReader, md);
                foreach (IlInstruction instr in patchIl)
                {
                    if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt)
                        continue;

                    ResolvedMember call = IlInspector.ResolveMember(mr, instr.Operand);
                    if (call.DeclaringType == NetworkSyncTypeName && call.Name == "Reset")
                    {
                        disconnectPatchCallsReset = true;
                        break;
                    }
                }
            }

            Assert.True(
                targetsGameNetworkManager && targetsDisconnectMethod,
                $"InteractionNetworkSyncDisconnectPatch must target GameNetworkManager.Disconnect " +
                $"(targetsGameNetworkManager={targetsGameNetworkManager}, targetsDisconnectMethod={targetsDisconnectMethod}).");
            Assert.True(
                disconnectPatchCallsReset,
                "InteractionNetworkSyncDisconnectPatch patch method must call LCInteractionNetworkSync.Reset() in compiled IL.");

            // 3. Verify LCInteractionNetworkSync.OnMessageReceived calls IsClientSenderAuthorized (and IsSenderAuthorized).
            MethodDefinitionHandle onMsgHandle = FindMethodDefinition(mr, syncTypeDef, "OnMessageReceived");
            Assert.False(onMsgHandle.IsNil, "LCInteractionNetworkSync.OnMessageReceived not found.");
            MethodDefinition onMsgDef = mr.GetMethodDefinition(onMsgHandle);
            List<IlInstruction> onMsgIl = IlInspector.DecodeMethodBody(peReader, onMsgDef);

            bool callsIsClientSenderAuthorized = false;
            bool callsIsSenderAuthorized = false;
            foreach (IlInstruction instr in onMsgIl)
            {
                if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt)
                    continue;

                ResolvedMember call = IlInspector.ResolveMember(mr, instr.Operand);
                if (call.DeclaringType == NetworkSyncTypeName && call.Name == "IsClientSenderAuthorized")
                    callsIsClientSenderAuthorized = true;
                else if (call.DeclaringType == NetworkSyncTypeName && call.Name == "IsSenderAuthorized")
                    callsIsSenderAuthorized = true;
            }

            Assert.True(
                callsIsClientSenderAuthorized,
                "LCInteractionNetworkSync.OnMessageReceived must call IsClientSenderAuthorized in compiled IL.");
            Assert.True(
                callsIsSenderAuthorized,
                "LCInteractionNetworkSync.OnMessageReceived must call IsSenderAuthorized in compiled IL.");

            // 4. Verify EnsureRegistered, SendPacket, and OnMessageReceived guard against NetworkManager.ShutdownInProgress.
            foreach (string guardedMethodName in new[] { "EnsureRegistered", "SendPacket", "OnMessageReceived" })
            {
                MethodDefinitionHandle guardedHandle = FindMethodDefinition(mr, syncTypeDef, guardedMethodName);
                Assert.False(guardedHandle.IsNil, $"LCInteractionNetworkSync.{guardedMethodName} not found.");
                List<IlInstruction> guardedIl = IlInspector.DecodeMethodBody(peReader, mr.GetMethodDefinition(guardedHandle));
                bool readsShutdownInProgress = false;
                foreach (IlInstruction instr in guardedIl)
                {
                    if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt)
                        continue;

                    ResolvedMember call = IlInspector.ResolveMember(mr, instr.Operand);
                    if (call.DeclaringType == "Unity.Netcode.NetworkManager" &&
                        call.Name == "get_ShutdownInProgress")
                    {
                        readsShutdownInProgress = true;
                        break;
                    }
                }

                Assert.True(
                    readsShutdownInProgress,
                    $"LCInteractionNetworkSync.{guardedMethodName} must check NetworkManager.ShutdownInProgress in compiled IL.");
            }
        }

        [Fact]
        public void RestoreDiagnosticsSyncObservedPlayerAvoidsUnityFakeNullInequality()
        {
            string dllPath = ResolveInteractionsAssemblyPath();

            using FileStream stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            MetadataReader mr = peReader.GetMetadataReader();

            const string diagnosticsTypeName =
                "Y4NGZInteractions.InteractionAnimationApi.InteractionAnimationApiRestoreDiagnostics";
            TypeDefinitionHandle diagTypeHandle = FindTypeDefinition(mr, diagnosticsTypeName);
            Assert.False(diagTypeHandle.IsNil, $"Type '{diagnosticsTypeName}' not found.");
            MethodDefinitionHandle syncHandle = FindMethodDefinition(
                mr, mr.GetTypeDefinition(diagTypeHandle), "SyncObservedPlayer");
            Assert.False(syncHandle.IsNil, "SyncObservedPlayer not found.");

            List<IlInstruction> il = IlInspector.DecodeMethodBody(peReader, mr.GetMethodDefinition(syncHandle));
            foreach (IlInstruction instr in il)
            {
                if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt)
                    continue;

                ResolvedMember call = IlInspector.ResolveMember(mr, instr.Operand);
                Assert.False(
                    call.DeclaringType == "UnityEngine.Object" && call.Name == "op_Inequality",
                    "SyncObservedPlayer must not use UnityEngine.Object.op_Inequality (fake-null skips Quit-to-Menu reset).");
            }
        }

        private static void CollectHarmonyPatchTargets(
            MetadataReader mr,
            CustomAttributeHandleCollection attributes,
            ref bool targetsGameNetworkManager,
            ref bool targetsDisconnectMethod)
        {
            foreach (CustomAttributeHandle attrHandle in attributes)
            {
                CustomAttribute attr = mr.GetCustomAttribute(attrHandle);
                string attrType = IlInspector.GetCustomAttributeTypeName(mr, attr);
                if (attrType != "HarmonyLib.HarmonyPatch")
                    continue;

                CustomAttributeValue<string> decoded = attr.DecodeValue(IlInspector.TypeProvider);
                foreach (CustomAttributeTypedArgument<string> arg in decoded.FixedArguments)
                    InspectHarmonyArg(arg.Value, ref targetsGameNetworkManager, ref targetsDisconnectMethod);

                foreach (CustomAttributeNamedArgument<string> named in decoded.NamedArguments)
                    InspectHarmonyArg(named.Value, ref targetsGameNetworkManager, ref targetsDisconnectMethod);
            }
        }

        private static void InspectHarmonyArg(object value, ref bool targetsGameNetworkManager, ref bool targetsDisconnectMethod)
        {
            if (value is string text)
            {
                if (text == "GameNetworkManager" || text.EndsWith(".GameNetworkManager", StringComparison.Ordinal))
                    targetsGameNetworkManager = true;
                else if (text == "Disconnect")
                    targetsDisconnectMethod = true;
            }
        }

        private static bool HasAnyHarmonyHookAttribute(MetadataReader mr, CustomAttributeHandleCollection attributes)
        {
            foreach (CustomAttributeHandle attrHandle in attributes)
            {
                string attrType = IlInspector.GetCustomAttributeTypeName(mr, mr.GetCustomAttribute(attrHandle));
                if (attrType == "HarmonyLib.HarmonyPostfix" ||
                    attrType == "HarmonyLib.HarmonyPrefix" ||
                    attrType == "HarmonyLib.HarmonyFinalizer")
                {
                    return true;
                }
            }

            return false;
        }

        private static TypeDefinitionHandle FindTypeDefinition(MetadataReader mr, string fullTypeName)
        {
            foreach (TypeDefinitionHandle handle in mr.TypeDefinitions)
            {
                if (IlInspector.GetFullTypeName(mr, handle) == fullTypeName)
                    return handle;
            }

            return default;
        }

        private static MethodDefinitionHandle FindMethodDefinition(MetadataReader mr, TypeDefinition typeDef, string methodName)
        {
            foreach (MethodDefinitionHandle handle in typeDef.GetMethods())
            {
                if (mr.GetString(mr.GetMethodDefinition(handle).Name) == methodName)
                    return handle;
            }

            return default;
        }

        private static int FindFirstRegisterNamedMessageHandlerIndex(MetadataReader mr, List<IlInstruction> instructions)
        {
            for (int i = 0; i < instructions.Count; i++)
            {
                IlInstruction instr = instructions[i];
                if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt)
                    continue;

                ResolvedMember call = IlInspector.ResolveMember(mr, instr.Operand);
                if (call.Name == "RegisterNamedMessageHandler" &&
                    call.DeclaringType == "Unity.Netcode.CustomMessagingManager")
                {
                    return i;
                }
            }

            return -1;
        }

        private static string ResolveInteractionsAssemblyPath()
        {
            string location = typeof(LCInteractionNetworkSync).Assembly.Location;
            Assert.False(string.IsNullOrEmpty(location), "Could not resolve Y4NGZInteractions.dll assembly location.");
            Assert.True(File.Exists(location), $"Compiled Y4NGZInteractions.dll not found at '{location}'.");
            return location;
        }

        private static IEnumerable<string> EnumerateRepoFiles(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                string current = stack.Pop();
                foreach (string file in Directory.EnumerateFiles(current))
                    yield return file;

                foreach (string dir in Directory.EnumerateDirectories(current))
                {
                    string name = Path.GetFileName(dir);
                    if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    stack.Push(dir);
                }
            }
        }

        private static string FindRepoRoot()
        {
            for (DirectoryInfo dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Y4NGZInteractions.slnx")))
                    return dir.FullName;
            }

            throw new InvalidOperationException($"Could not locate Y4NGZInteractions.slnx above '{AppContext.BaseDirectory}'.");
        }

        private readonly struct IlInstruction
        {
            public IlInstruction(int offset, OpCode opCode, int operand)
            {
                Offset = offset;
                OpCode = opCode;
                Operand = operand;
            }

            public int Offset { get; }
            public OpCode OpCode { get; }
            public int Operand { get; }
        }

        private readonly struct ResolvedMember
        {
            public ResolvedMember(string declaringType, string name, ImmutableArray<string> genericArguments)
            {
                DeclaringType = declaringType;
                Name = name;
                GenericArguments = genericArguments;
            }

            public string DeclaringType { get; }
            public string Name { get; }
            public ImmutableArray<string> GenericArguments { get; }
        }

        private static class IlInspector
        {
            private static readonly OpCode[] SingleByteOpCodes = new OpCode[256];
            private static readonly OpCode[] MultiByteOpCodes = new OpCode[256];

            internal static readonly SimpleTypeProvider TypeProvider = new SimpleTypeProvider();

            static IlInspector()
            {
                foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    if (!(field.GetValue(null) is OpCode opCode))
                        continue;

                    ushort value = (ushort)opCode.Value;
                    if (value < 0x100)
                        SingleByteOpCodes[value] = opCode;
                    else if ((value & 0xFF00) == 0xFE00)
                        MultiByteOpCodes[value & 0xFF] = opCode;
                }
            }

            internal static List<IlInstruction> DecodeMethodBody(PEReader peReader, MethodDefinition methodDef)
            {
                var result = new List<IlInstruction>();
                if (methodDef.RelativeVirtualAddress == 0)
                    return result;

                MethodBodyBlock body = peReader.GetMethodBody(methodDef.RelativeVirtualAddress);
                byte[] bytes = body.GetILBytes() ?? Array.Empty<byte>();
                ReadOnlySpan<byte> il = bytes;

                int pos = 0;
                while (pos < il.Length)
                {
                    int offset = pos;
                    byte first = il[pos++];
                    OpCode opCode;
                    if (first == 0xFE)
                    {
                        if (pos >= il.Length)
                            break;
                        opCode = MultiByteOpCodes[il[pos++]];
                    }
                    else
                    {
                        opCode = SingleByteOpCodes[first];
                    }

                    int operand = 0;
                    switch (opCode.OperandType)
                    {
                        case OperandType.InlineNone:
                            break;
                        case OperandType.ShortInlineBrTarget:
                        case OperandType.ShortInlineI:
                            operand = (sbyte)il[pos];
                            pos += 1;
                            break;
                        case OperandType.ShortInlineVar:
                            operand = il[pos];
                            pos += 1;
                            break;
                        case OperandType.InlineVar:
                            operand = BinaryPrimitives.ReadUInt16LittleEndian(il.Slice(pos, 2));
                            pos += 2;
                            break;
                        case OperandType.InlineBrTarget:
                        case OperandType.InlineField:
                        case OperandType.InlineI:
                        case OperandType.InlineMethod:
                        case OperandType.InlineSig:
                        case OperandType.InlineString:
                        case OperandType.InlineTok:
                        case OperandType.InlineType:
                        case OperandType.ShortInlineR:
                            operand = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4));
                            pos += 4;
                            break;
                        case OperandType.InlineI8:
                        case OperandType.InlineR:
                            pos += 8;
                            break;
                        case OperandType.InlineSwitch:
                            int count = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4));
                            operand = count;
                            pos += 4 + (count * 4);
                            break;
                        default:
                            throw new InvalidOperationException($"Unsupported IL operand type {opCode.OperandType} at IL_{offset:X4}.");
                    }

                    result.Add(new IlInstruction(offset, opCode, operand));
                }

                return result;
            }

            internal static TypeDefinitionHandle UnwrapCompilerGeneratedOwner(MetadataReader mr, TypeDefinitionHandle handle)
            {
                TypeDefinitionHandle current = handle;
                while (true)
                {
                    TypeDefinition def = mr.GetTypeDefinition(current);
                    if (!def.IsNested)
                        return current;

                    string simpleName = mr.GetString(def.Name);
                    if (simpleName.IndexOf('<') < 0)
                        return current;

                    TypeDefinitionHandle enclosing = def.GetDeclaringType();
                    if (enclosing.IsNil)
                        return current;

                    current = enclosing;
                }
            }

            internal static string GetCustomAttributeTypeName(MetadataReader mr, CustomAttribute attribute)
            {
                return ResolveMember(mr, MetadataTokens.GetToken(attribute.Constructor)).DeclaringType;
            }

            internal static ResolvedMember ResolveMember(MetadataReader mr, int token)
            {
                EntityHandle handle = MetadataTokens.EntityHandle(token);
                switch (handle.Kind)
                {
                    case HandleKind.FieldDefinition:
                    {
                        FieldDefinition fd = mr.GetFieldDefinition((FieldDefinitionHandle)handle);
                        return new ResolvedMember(GetFullTypeName(mr, fd.GetDeclaringType()), mr.GetString(fd.Name), ImmutableArray<string>.Empty);
                    }
                    case HandleKind.MethodDefinition:
                    {
                        MethodDefinition md = mr.GetMethodDefinition((MethodDefinitionHandle)handle);
                        return new ResolvedMember(GetFullTypeName(mr, md.GetDeclaringType()), mr.GetString(md.Name), ImmutableArray<string>.Empty);
                    }
                    case HandleKind.MemberReference:
                    {
                        MemberReference mref = mr.GetMemberReference((MemberReferenceHandle)handle);
                        return new ResolvedMember(GetEntityTypeName(mr, mref.Parent), mr.GetString(mref.Name), ImmutableArray<string>.Empty);
                    }
                    case HandleKind.MethodSpecification:
                    {
                        MethodSpecification mspec = mr.GetMethodSpecification((MethodSpecificationHandle)handle);
                        ResolvedMember baseMember = ResolveMember(mr, MetadataTokens.GetToken(mspec.Method));
                        ImmutableArray<string> genericArgs = mspec.DecodeSignature(TypeProvider, null);
                        return new ResolvedMember(baseMember.DeclaringType, baseMember.Name, genericArgs);
                    }
                    default:
                        return new ResolvedMember(string.Empty, string.Empty, ImmutableArray<string>.Empty);
                }
            }

            internal static string GetEntityTypeName(MetadataReader mr, EntityHandle handle)
            {
                switch (handle.Kind)
                {
                    case HandleKind.TypeDefinition:
                        return GetFullTypeName(mr, (TypeDefinitionHandle)handle);
                    case HandleKind.TypeReference:
                        return GetFullTypeName(mr, (TypeReferenceHandle)handle);
                    case HandleKind.TypeSpecification:
                        return mr.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(TypeProvider, null);
                    case HandleKind.MethodDefinition:
                        return GetFullTypeName(mr, mr.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType());
                    default:
                        return string.Empty;
                }
            }

            internal static string GetFullTypeName(MetadataReader mr, TypeDefinitionHandle handle)
            {
                if (handle.IsNil)
                    return string.Empty;

                TypeDefinition td = mr.GetTypeDefinition(handle);
                string name = mr.GetString(td.Name);
                if (td.IsNested)
                {
                    string parent = GetFullTypeName(mr, td.GetDeclaringType());
                    return string.IsNullOrEmpty(parent) ? name : $"{parent}+{name}";
                }

                string ns = mr.GetString(td.Namespace);
                return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            }

            internal static string GetFullTypeName(MetadataReader mr, TypeReferenceHandle handle)
            {
                if (handle.IsNil)
                    return string.Empty;

                TypeReference tr = mr.GetTypeReference(handle);
                string name = mr.GetString(tr.Name);
                if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    string parent = GetFullTypeName(mr, (TypeReferenceHandle)tr.ResolutionScope);
                    return string.IsNullOrEmpty(parent) ? name : $"{parent}+{name}";
                }

                string ns = mr.GetString(tr.Namespace);
                return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            }

            internal sealed class SimpleTypeProvider : ISignatureTypeProvider<string, object>, ICustomAttributeTypeProvider<string>
            {
                public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
                public string GetByReferenceType(string elementType) => elementType + "&";
                public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
                public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
                    $"{genericType}<{string.Join(", ", typeArguments)}>";
                public string GetGenericMethodParameter(object genericContext, int index) => $"!!{index}";
                public string GetGenericTypeParameter(object genericContext, int index) => $"!{index}";
                public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
                public string GetPinnedType(string elementType) => elementType;
                public string GetPointerType(string elementType) => elementType + "*";
                public string GetSZArrayType(string elementType) => elementType + "[]";
                public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
                    GetFullTypeName(reader, handle);
                public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
                    GetFullTypeName(reader, handle);
                public string GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
                    reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

                public string GetSystemType() => "System.Type";

                public string GetTypeFromSerializedName(string name)
                {
                    if (string.IsNullOrEmpty(name))
                        return string.Empty;
                    int comma = name.IndexOf(',');
                    return comma >= 0 ? name.Substring(0, comma).Trim() : name.Trim();
                }

                public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;

                public bool IsSystemType(string type) => type == "System.Type";

                public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
                {
                    PrimitiveTypeCode.Boolean => "System.Boolean",
                    PrimitiveTypeCode.Byte => "System.Byte",
                    PrimitiveTypeCode.SByte => "System.SByte",
                    PrimitiveTypeCode.Char => "System.Char",
                    PrimitiveTypeCode.Int16 => "System.Int16",
                    PrimitiveTypeCode.UInt16 => "System.UInt16",
                    PrimitiveTypeCode.Int32 => "System.Int32",
                    PrimitiveTypeCode.UInt32 => "System.UInt32",
                    PrimitiveTypeCode.Int64 => "System.Int64",
                    PrimitiveTypeCode.UInt64 => "System.UInt64",
                    PrimitiveTypeCode.Single => "System.Single",
                    PrimitiveTypeCode.Double => "System.Double",
                    PrimitiveTypeCode.String => "System.String",
                    PrimitiveTypeCode.Object => "System.Object",
                    PrimitiveTypeCode.IntPtr => "System.IntPtr",
                    PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
                    PrimitiveTypeCode.TypedReference => "System.TypedReference",
                    PrimitiveTypeCode.Void => "System.Void",
                    _ => typeCode.ToString(),
                };
            }
        }
    }
}
