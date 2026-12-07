using Khorde.Entities;
using Khorde.Expr;
using Khorde.Query;
using System;
using System.Text;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.NetCode;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace Khorde.Behavior
{
	[UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
	public partial struct BehaviorTreeUpdateSystem : ISystem
	{
		void ISystem.OnCreate(ref SystemState state)
		{
			state.IgnoreCreateQueryInOnUpdateWarning();
			state.AddDependency<BTExecTrace>();
#if UNITY_EDITOR
			state.AddDependency<BTUtilityDebug>();
#endif
		}

		[BurstCompile]
		struct UpdateJob : IJobChunk
		{
			public ExprJobComponentTypeHandles typeHandles;
			public ExprJobComponentLookups componentLookups;
			public BlobAssetReference<BTData> btData;
			public ComponentTypeHandle<BTState> stateTypeHandle;
			public BufferTypeHandle<BTThread> threadTypeHandle;
			public BufferTypeHandle<BTStackFrame> stackTypeHandle;
			public BufferTypeHandle<BTExecTrace> traceHandle;
#if UNITY_EDITOR
			public BufferTypeHandle<BTUtilityDebug> utilityDebugHandle;
#endif
			public BufferTypeHandle<BehaviorTreeInvocation> invokeHandle;
			public BufferTypeHandle<ExpressionBlackboardStorage> blackboardTypeHandle;
			public SharedComponentTypeHandle<ExpressionBlackboardLayouts> blackboardLayoutsTypeHandle;
			public SharedComponentTypeHandle<QueryAssetRegistration> queriesTypeHandle;
			public ComponentTypeHandle<PendingQuery> pendingQueryHandle;
			public Hash128 dataHash;
			public float now;
			public float deltaTime;

			public unsafe void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
			{
				typeHandles.Initialize(chunk);

				var states = chunk.GetNativeArray(ref stateTypeHandle).AsSpan();
				var threads = chunk.GetBufferAccessor(ref threadTypeHandle);
				var stacks = chunk.GetBufferAccessor(ref stackTypeHandle);
				var traces = chunk.GetBufferAccessor(ref traceHandle);
#if UNITY_EDITOR
				BufferAccessor<BTUtilityDebug> utilityDebugs = default;
				utilityDebugs = chunk.GetBufferAccessor(ref utilityDebugHandle);
#endif
				var invokes = chunk.GetBufferAccessor(ref invokeHandle);
				var blackboards = chunk.GetBufferAccessor(ref blackboardTypeHandle);
				var lookups = componentLookups.Lookups;
				var layouts = chunk.GetSharedComponent(blackboardLayoutsTypeHandle);
				ref var layout = ref layouts.FindLayout(dataHash);

				NativeArray<BlobAssetReference<QSData>> queries = default;
				EnabledMask pendingQueryEnabledMask = default;
				NativeArray<PendingQuery> pendingQueries = default;

				if(btData.Value.HasFlag(BTData.Flags.HasQueries))
				{
					queries = chunk.GetSharedComponent(queriesTypeHandle).Assets;
					pendingQueryEnabledMask = chunk.GetEnabledMask(ref pendingQueryHandle);
					pendingQueries = chunk.GetNativeArray(ref pendingQueryHandle);
				}

#if UNITY_EDITOR
				if(btData.Value.HasFlag(BTData.Flags.HasUtilitySelectors))
				{
					utilityDebugs = chunk.GetBufferAccessor(ref utilityDebugHandle);
				}
#endif

				var invokeEnabledMask = chunk.GetEnabledMask(ref invokeHandle);

				PendingQuery defaultValue = default;

				var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
				while(enumerator.NextEntityIndex(out var entityIndex))
				{
					EnabledRefRW<PendingQuery> pendingQueryEnabled = default;
					if(btData.Value.HasFlag(BTData.Flags.HasQueries))
						pendingQueryEnabled = pendingQueryEnabledMask.GetEnabledRefRW<PendingQuery>(entityIndex);

					var invokeEnabled = invokeEnabledMask.GetEnabledRefRW<BehaviorTreeInvocation>(entityIndex);

					DynamicBuffer<BTExecTrace> trace = default;
					if(traces.Length > 0)
					{
						trace = traces[entityIndex];
						trace.Clear();
					}

#if UNITY_EDITOR
					DynamicBuffer<BTUtilityDebug> utilityDebug = default;
					if(btData.Value.HasFlag(BTData.Flags.HasUtilitySelectors) && utilityDebugs.Length > 0)
					{
						utilityDebug = utilityDebugs[entityIndex];
					}
#endif

					BehaviorTreeExecution.Execute(
						ref btData.Value,
						ref states[entityIndex],
						threads[entityIndex],
						stacks[entityIndex],
						invokes[entityIndex],
						invokeEnabled,
						blackboards[entityIndex].AsNativeArray(),
						ref layout,
						queries,
						pendingQueryEnabled,
						ref (pendingQueries.IsCreated ? ref pendingQueries.UnsafeElementAt(entityIndex) : ref defaultValue),
						typeHandles.GetComponents(entityIndex),
						lookups,
						now,
						deltaTime,
						trace
#if UNITY_EDITOR
						, utilityDebug
#endif
						);
				}
			}
		}

		[BurstCompile]
		void ISystem.OnUpdate(ref SystemState state)
		{
			if(!CreateQueries(ref state))
			{
				return;
			}

			foreach(var (queryHolder, typeHandleHolder, lookupHolder, tree) in SystemAPI.Query<BTQueryHolder, DynamicBuffer<ExprSystemTypeHandleHolder>, DynamicBuffer<ExprSystemComponentLookupHolder>, BehaviorTree>())
			{
				var job = new UpdateJob
				{
					btData = tree.tree,
					now = (float)SystemAPI.Time.ElapsedTime,
					deltaTime = (float)SystemAPI.Time.DeltaTime,
					stateTypeHandle = SystemAPI.GetComponentTypeHandle<BTState>(),
					threadTypeHandle = SystemAPI.GetBufferTypeHandle<BTThread>(),
					stackTypeHandle = SystemAPI.GetBufferTypeHandle<BTStackFrame>(),
					traceHandle = SystemAPI.GetBufferTypeHandle<BTExecTrace>(),
#if UNITY_EDITOR
					utilityDebugHandle = SystemAPI.GetBufferTypeHandle<BTUtilityDebug>(),
#endif
					invokeHandle = SystemAPI.GetBufferTypeHandle<BehaviorTreeInvocation>(),
					blackboardTypeHandle = SystemAPI.GetBufferTypeHandle<ExpressionBlackboardStorage>(),
					blackboardLayoutsTypeHandle = SystemAPI.GetSharedComponentTypeHandle<ExpressionBlackboardLayouts>(),
					queriesTypeHandle = SystemAPI.GetSharedComponentTypeHandle<QueryAssetRegistration>(),
					pendingQueryHandle = SystemAPI.GetComponentTypeHandle<PendingQuery>(),
					dataHash = tree.tree.GetHash(),
				};

				foreach(ref var holder in typeHandleHolder.AsNativeArray().AsSpan())
				{
					holder.typeHandle.Update(ref state);
					job.typeHandles.AddType(holder);
				}

				foreach(ref var holder in lookupHolder.AsNativeArray().AsSpan())
				{
					holder.componentLookup.Update(ref state);
					job.componentLookups.AddLookup(holder);
				}

				// int entityCount = queryHolder.query.CalculateEntityCount();
				// if(entityCount == 0)
				// {
				// 	var descs = queryHolder.query.GetEntityQueryDescs();
				// 	Debug.Log($"no entities for query [{string.Join(", ", descs.Select(d => "[" + string.Join(", ", d.All.Select(c => c.GetManagedType().FullName)) + "]"))}]");
				// }

				queryHolder.query.SetSharedComponentFilter(tree);

				state.Dependency = job.ScheduleParallelByRef(queryHolder.query, state.Dependency);
			}
		}

		private bool CreateQueries(ref SystemState state)
		{
			state.EntityManager.GetAllUniqueSharedComponents<BehaviorTree>(out var values, Allocator.Temp);

			var holderQuery = SystemAPI.QueryBuilder()
				.WithAllRW<BTQueryHolder>()
				.WithAllRW<ExprSystemTypeHandleHolder>()
				.WithAllRW<ExprSystemComponentLookupHolder>()
				.WithAll<BehaviorTree>()
				.Build();

			bool clientWorld = (state.WorldUnmanaged.Flags & WorldFlags.GameClient) == WorldFlags.GameClient;

			foreach(var value in values)
			{
				if(!value.tree.IsCreated)
					continue;

				holderQuery.AddSharedComponentFilter(value);

				if(holderQuery.IsEmpty)
				{
					// create a query-holder entity matching this behaviortree asset

					Span<ComponentType> types = stackalloc ComponentType[3];
					types[0] = ComponentType.ReadOnly<BTQueryHolder>();
					types[1] = ComponentType.ReadWrite<ExprSystemTypeHandleHolder>();
					types[2] = ComponentType.ReadWrite<ExprSystemComponentLookupHolder>();

					var queryHolder = state.EntityManager.CreateEntity(types);

					var builder = new EntityQueryBuilder(Allocator.Temp);

					var instanceComponents = new NativeList<ComponentType>(Allocator.Temp)
					{
						ComponentType.ReadOnly<BehaviorTree>(),
						ComponentType.ReadWrite<BTState>(),
						ComponentType.ReadWrite<BTThread>(),
						ComponentType.ReadWrite<BTStackFrame>(),
						ComponentType.ReadWrite<ExpressionBlackboardStorage>(),
						ComponentType.ReadWrite<ExpressionBlackboardLayouts>(),
					};

					if(clientWorld)
					{
						instanceComponents.Add(ComponentType.ReadOnly<PredictedGhost>());
						instanceComponents.Add(ComponentType.ReadOnly<Simulate>());
					}

					ref var btData = ref value.tree.Value;

					if(btData.HasFlag(BTData.Flags.HasQueries))
					{
						instanceComponents.Add(ComponentType.ReadOnly<QueryAssetRegistration>());
					}

					var typeHandles = state.EntityManager.GetBuffer<ExprSystemTypeHandleHolder>(queryHolder);
					var lookups = state.EntityManager.GetBuffer<ExprSystemComponentLookupHolder>(queryHolder);

					if(!ExpressionSystemUtility.TryAddQueriesAndComponents(ref state, ref btData.exprData, ref typeHandles, ref lookups, instanceComponents))
					{
						Debug.LogError($"Failed to create queries / components for {value.tree.GetHash().ToStringBurst()}");
						state.Enabled = false;
						return false;
					}

					builder.WithAll(ref instanceComponents);

					if(btData.HasFlag(BTData.Flags.HasQueries))
					{
						builder.WithPresentRW<PendingQuery>();
					}

					builder.WithPresent<BehaviorTreeInvocation>();

					var btQuery = state.GetEntityQuery(builder);

					builder.Reset();
					builder.WithAll<BehaviorTree>();
					builder.WithNone<BTQueryHolder>();

					// require BTState (enabled) so entities with it disabled don't get flagged
					builder.WithAll<BTState>();

					if(clientWorld)
					{
						builder.WithAll<Simulate>();
					}

					var debugQuery = state.GetEntityQuery(builder);

					state.EntityManager.AddSharedComponent(queryHolder, value);
					state.EntityManager.SetComponentData(queryHolder, new BTQueryHolder
					{
						query = btQuery,
						debugQuery = debugQuery,
					});

					FixedString128Bytes name = default;
					value.tree.Value.exprData.assetName.CopyTo(ref name);
					Debug.Log($"Created queries / components for Behavior Tree asset {name} ({value.tree.GetHash().ToStringBurst()})");
				}

				holderQuery.ResetFilter();
			}

			return true;
		}
	}

	[UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
	[UpdateBefore(typeof(BehaviorTreeUpdateSystem))]
	public partial class BehaviorTreeDebugSystem : SystemBase
	{
		NativeHashSet<Entity> warnedEntities;
		StringBuilder sb;

		protected override void OnCreate()
		{
			warnedEntities = new(0, Allocator.Persistent);
			sb = new();

			if(Application.isEditor)
			{
				EntityManager.AddComponent<BehaviorTreeDebugEnable>(SystemHandle);
			}

			RequireForUpdate<BehaviorTreeDebugEnable>();
		}

		protected override void OnDestroy()
		{
			warnedEntities.Dispose();
		}

		protected override void OnUpdate()
		{
			foreach(var (queryHolder, typeHandleHolder, lookupHolder, tree) in SystemAPI.Query<BTQueryHolder, DynamicBuffer<ExprSystemTypeHandleHolder>, DynamicBuffer<ExprSystemComponentLookupHolder>, BehaviorTree>())
			{
				EntityQueryDesc[] descs = null;

				queryHolder.query.SetSharedComponentFilter(tree);
				queryHolder.debugQuery.SetSharedComponentFilter(tree);

				if(queryHolder.query.CalculateEntityCount() != queryHolder.debugQuery.CalculateEntityCount())
				{
					foreach(var entity in queryHolder.debugQuery.ToEntityArray(Allocator.Temp))
					{
						if(!warnedEntities.Add(entity))
							continue;

						if(queryHolder.query.Matches(entity))
							continue;

						descs ??= queryHolder.query.GetEntityQueryDescs();

						sb.Clear();

						FixedString128Bytes name = default;
						tree.tree.Value.exprData.assetName.CopyTo(ref name);
						sb.Append($"entity {entity} has BehaviorTree{{{name}}} but the following rules don't match: ");

						string intr = "{{ ";

						foreach(var desc in descs)
						{
							sb.Append(intr);
							intr = "";

							if(desc.All.Length > 0)
							{
								sb.Append(intr);
								sb.Append("all:[");
								intr = "";

								foreach(var type in desc.All)
								{
									if(!EntityManager.HasComponent(entity, type))
									{
										sb.Append(intr);
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
									else if(type.TypeIndex.IsEnableable && !EntityManager.IsComponentEnabled(entity, type))
									{
										sb.Append(intr);
										sb.Append('*');
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
								}

								sb.Append("]");
								intr = ", ";
							}

							if(desc.None.Length > 0)
							{
								sb.Append(intr);
								sb.Append("none:[");
								intr = "";

								foreach(var type in desc.None)
								{
									if(EntityManager.HasComponent(entity, type))
									{
										sb.Append(intr);
										if(type.TypeIndex.IsEnableable && EntityManager.IsComponentEnabled(entity, type))
											sb.Append('*');
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
								}

								sb.Append("]");
								intr = ", ";
							}

							if(desc.Absent.Length > 0)
							{
								sb.Append(intr);
								sb.Append("absent:[");
								intr = "";

								foreach(var type in desc.Absent)
								{
									if(EntityManager.HasComponent(entity, type))
									{
										sb.Append(intr);
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
								}

								sb.Append("]");
								intr = ", ";
							}

							if(desc.Present.Length > 0)
							{
								sb.Append(intr);
								sb.Append("present:[");
								intr = "";

								foreach(var type in desc.Present)
								{
									if(!EntityManager.HasComponent(entity, type))
									{
										sb.Append(intr);
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
								}

								sb.Append("]");
								intr = ", ";
							}

							if(desc.Disabled.Length > 0)
							{
								sb.Append(intr);
								sb.Append("disabled:[");
								intr = "";

								foreach(var type in desc.Disabled)
								{
									if(!EntityManager.HasComponent(entity, type))
									{
										sb.Append(intr);
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
									else if(type.TypeIndex.IsEnableable && EntityManager.IsComponentEnabled(entity, type))
									{
										sb.Append(intr);
										sb.Append('*');
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
								}

								sb.Append("]");
								intr = ", ";
							}

							if(desc.Any.Length > 0)
							{
								sb.Append(intr);
								sb.Append("any:[");
								intr = "";

								bool foundAny = false;
								foreach(var type in desc.Any)
								{
									if(EntityManager.HasComponent(entity, type) && (!type.TypeIndex.IsEnableable || EntityManager.IsComponentEnabled(entity, type)))
									{
										foundAny = true;
										break;
									}
								}

								if(!foundAny)
								{
									foreach(var type in desc.Disabled)
									{
										sb.Append(intr);
										if(type.TypeIndex.IsEnableable && EntityManager.HasComponent(entity, type))
											sb.Append('*');
										sb.Append(type.GetManagedType().FullName);
										intr = ", ";
									}
								}

								sb.Append("]");
								intr = ", ";
							}

							sb.Append(" }}");
							intr = ", {{ ";
						}

						UnityEngine.Debug.LogError(sb.ToString());
					}

				}
			}

			foreach(var (trace, entity) in SystemAPI.Query<DynamicBuffer<BTExecTrace>>().WithEntityAccess())
			{
				sb.Clear();

				foreach(var ev in trace)
				{
					sb.Append("Entity(");
					sb.Append(entity.Index);
					sb.Append(':');
					sb.Append(entity.Version);
					sb.Append(") ");
					ev.AppendTo(sb);
					sb.Append('\n');
				}

				UnityEngine.Debug.Log(sb.ToString());
			}
		}
	}

	public struct BTQueryHolder : IComponentData
	{
		/// <summary>
		/// Query matching all entities with a <see cref="BehaviorTree"/>
		/// component with a particular value. Each distinct BehaviorTree
		/// (corresponding to a distinct BT Graph) gets its own query with a
		/// configured shared component filter. Used to update behavior trees
		/// with an IJobChunk.
		/// </summary>
		public EntityQuery query;

		/// <summary>
		/// Query matching all entities with a <see cref="BehaviorTree"/>
		/// component with a particular value. This query does not contain any
		/// other components required by the tree, and can be used to detect
		/// missing required components from entities with a behavior tree.
		/// </summary>
		public EntityQuery debugQuery;
	}
}