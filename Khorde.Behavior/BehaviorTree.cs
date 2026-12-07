using Khorde.Expr;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unity.Entities;
using Unity.NetCode;
using Random = Unity.Mathematics.Random;

namespace Khorde.Behavior
{
	public struct BehaviorTree : ISharedComponentData
	{
		public BlobAssetReference<BTData> tree;
	}

	public struct BTState : IComponentData, IEnableableComponent
	{
		// only one stack at a time can execute a query; others must wait
		int queryExecutorStackIndexPlusOne;

		public int QueryExecutorThreadIndex
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => queryExecutorStackIndexPlusOne - 1;
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			set => queryExecutorStackIndexPlusOne = value + 1;
		}

		public int threadIdCounter;
		public Random random;
		[MarshalAs(UnmanagedType.U1)]
		public bool initialized;
		[MarshalAs(UnmanagedType.U1)]
		public bool logFailures;
	}

	[InternalBufferCapacity(2)]
	public struct BTThread : IBufferElementData
	{
		/// <summary>
		/// Offset into the <see cref="BTStackFrame"/> buffer where this thread's stack starts
		/// </summary>
		public int frameOffset;

		/// <summary>
		/// Number of frames currently in this thread's stack
		/// </summary>
		public int frameCount;

		/// <summary>
		/// Thread id, currently just used for tracing and debugging.
		/// </summary>
		public int threadId;

		/// <summary>
		/// Index of the owning thread.
		/// </summary>
		public int ownerThreadIndex;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int GetEndOffset() => frameOffset + frameCount;

		// below: misc. per-thread state

		/// <summary>
		/// Start time for the current Wait operation, if there is one on this thread
		/// </summary>
		public float waitStartTime;

		/// <summary>
		/// Duration for the current Wait operation, if there is one on this thread.
		/// </summary>
		public float waitDuration;
	}

	[InternalBufferCapacity(8)]
	public struct BTStackFrame : IBufferElementData
	{
		[GhostField] public BTExecNodeId nodeId;
		[GhostField] public byte childIndex;

		// index of the exec output being currently executed, if there are more
		// stack frames; used to detect the execution wire for debug viz
		[GhostField] public byte execOutputIndex;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static implicit operator BTStackFrame(BTExecNodeId nodeId) => new() { nodeId = nodeId };
	}

	[InternalBufferCapacity(0)]
	public struct BTUtilityDebug : IBufferElementData
	{
		public float value;
	}

	[InternalBufferCapacity(0)]
	public struct BTExecTrace : IBufferElementData
	{
		public BTExecNodeId nodeId;
		public BTExec.BTExecType type;
		public Event @event;
		public int threadId;
		public int depth;
		public int cycle;

		public BTExecTrace(BTExecNodeId nodeId, BTExec.BTExecType type, Event @event, int threadId, int depth, int cycle)
		{
			this.nodeId = nodeId;
			this.type = type;
			this.@event = @event;
			this.threadId = threadId;
			this.depth = depth;
			this.cycle = cycle;
		}

		public enum Event : byte
		{
			Spawn,
			Resume,
			Call,
			Return,
			Fail,
			Catch,
			Yield,
			Wait,
			Abort,
		}

		public override string ToString() => $"{{{threadId}}} [{type}.{nodeId.index}] {depth}> {@event} @{cycle}";

		public void AppendTo(System.Text.StringBuilder sb)
		{
			sb.Append('{');
			sb.Append(threadId);
			sb.Append("} [");
			sb.Append(type);
			sb.Append('.');
			sb.Append(nodeId.index);
			sb.Append("] ");
			sb.Append(depth);
			sb.Append("> ");
			sb.Append(@event);
			sb.Append(" @");
			sb.Append(cycle);
		}

		#region Equality
		public bool Equals(in BTExecTrace other) =>
			nodeId.index == other.nodeId.index &&
			type == other.type &&
			@event == other.@event &&
			threadId == other.threadId &&
			depth == other.depth;

		public override int GetHashCode()
		{
			int hashCode = 17;
			hashCode = hashCode * 23 + nodeId.index.GetHashCode();
			hashCode = hashCode * 23 + type.GetHashCode();
			hashCode = hashCode * 23 + @event.GetHashCode();
			hashCode = hashCode * 23 + threadId.GetHashCode();
			hashCode = hashCode * 23 + depth.GetHashCode();
			return hashCode;
		}

		public override bool Equals(object obj) => obj is BTExecTrace trace && Equals(trace);
		#endregion
	}

	public struct BTData
	{
		public const int SchemaVersion = 18
			| (BlobExpressionData.SchemaVersion << 16);

		public BlobExpressionData exprData;
		public BlobArray<BTExec> execs;
		public BlobArray<UnityEngine.Hash128> execNodeIds;
		public BlobArray<UnityEngine.Hash128> utilityPreviewPortIds;
		public struct PortPair
		{
			public UnityEngine.Hash128 output;
			public UnityEngine.Hash128 input;
		}
		public struct ExecPorts
		{
			// indexed by childIndex during execution; used for debug-visualizing exec wires
			public BlobArray<PortPair> pairs;
		}
		public BlobArray<ExecPorts> execNodeExecPorts;
		public BlobArray<BlobArray<UnityEngine.Hash128>> execNodeSubgraphStacks;
		public Flags flags;
		public UnityEngine.Hash128 graphId;

		public bool HasFlag(Flags flag) => (this.flags & flag) == flag;

		[Flags]
		public enum Flags : uint
		{
			None = 0,
			HasQueries = 1 << 0,
			HasUtilitySelectors = 1 << 1,
		}

		public BTExecNodeId Root
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get
			{
				// the root is always at index 1; index 0 is reserved for Nop
				return new(1);
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public ref BTExec GetNode(BTExecNodeId id) => ref execs[id.index];
	}

	/// <summary>
	/// Create an entity with this tag component in the world to allow the <see
	/// cref="BehaviorTreeDebugSystem"/> to run. The system creates the tag
	/// automatically when running in the editor.
	/// </summary>
	public struct BehaviorTreeDebugEnable : IComponentData { }
}
