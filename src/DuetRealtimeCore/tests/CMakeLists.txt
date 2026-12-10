# Host-side unit tests. These need no hardware, so they run in CI/the devcontainer.
#
# The motion tests link duet_motion rather than duet_realtime_core: the motion engine is deliberately
# independent of the SPI interface, so it can be exercised entirely offline against a clock and a
# scheduling sink the test controls.
function(duet_realtime_core_add_test name)
    add_executable(${name} ${ARGN})
    target_include_directories(${name} PRIVATE ${CMAKE_CURRENT_SOURCE_DIR})
    add_test(NAME ${name} COMMAND ${name})
    # Each runs in seconds; a test that hangs, such as on a lock a thread never releases, fails instead
    set_tests_properties(${name} PROPERTIES TIMEOUT 120)
endfunction()

duet_realtime_core_add_test(ring_buffer_tests RingBufferTests.cpp)
target_link_libraries(ring_buffer_tests PRIVATE duet_realtime_core)

# The socket transport against an in-process peer speaking the SocketLinkFormats framing. That peer
# is the executable specification the C# fake endpoint in src/SystemTests follows.
duet_realtime_core_add_test(socket_transport_tests SocketTransportTests.cpp)

# The emulator link that carries the SPI transport's bus and lines to an emulated controller,
# against an in-process peer playing the emulator's side of EmulatorLinkFormats.h
duet_realtime_core_add_test(emulator_link_tests EmulatorLinkTests.cpp)
target_link_libraries(emulator_link_tests PRIVATE duet_realtime_core)

# The handshake with the IAP program, which the socket transport has no equivalent of
duet_realtime_core_add_test(iap_ready_line_tests IapReadyLineTests.cpp)
target_link_libraries(iap_ready_line_tests PRIVATE duet_realtime_core)
target_link_libraries(socket_transport_tests PRIVATE duet_realtime_core)

# The local time base a bench can pin, the wake-ups that follow it and the activity a bench waits on
duet_realtime_core_add_test(local_clock_tests LocalClockTests.cpp)
target_link_libraries(local_clock_tests PRIVATE duet_motion)

# The inbound events the activity count holds from LinkService posting them until they are consumed
duet_realtime_core_add_test(activity_event_tests ActivityEventTests.cpp)
target_link_libraries(activity_event_tests PRIVATE duet_realtime_core)

duet_realtime_core_add_test(seqlock_tests SeqLockTests.cpp)
target_link_libraries(seqlock_tests PRIVATE duet_motion)

duet_realtime_core_add_test(checked_move_tests CheckedMoveTests.cpp)
target_link_libraries(checked_move_tests PRIVATE duet_motion)

duet_realtime_core_add_test(step_timer_tests StepTimerTests.cpp)
target_link_libraries(step_timer_tests PRIVATE duet_motion)

duet_realtime_core_add_test(move_segment_tests MoveSegmentTests.cpp)
target_link_libraries(move_segment_tests PRIVATE duet_motion)

duet_realtime_core_add_test(drive_tracker_tests DriveTrackerTests.cpp)
target_link_libraries(drive_tracker_tests PRIVATE duet_motion)

duet_realtime_core_add_test(motion_system_tests MotionSystemTests.cpp)
target_link_libraries(motion_system_tests PRIVATE duet_motion)

duet_realtime_core_add_test(dda_ring_tests DdaRingTests.cpp)
target_link_libraries(dda_ring_tests PRIVATE duet_motion)

duet_realtime_core_add_test(schedule_move_builder_tests ScheduleMoveBuilderTests.cpp)
target_link_libraries(schedule_move_builder_tests PRIVATE duet_motion)

duet_realtime_core_add_test(move_params_layout_tests MoveParamsLayoutTests.cpp)
target_link_libraries(move_params_layout_tests PRIVATE duet_motion)

duet_realtime_core_add_test(machine_config_layout_tests MachineConfigLayoutTests.cpp)
target_link_libraries(machine_config_layout_tests PRIVATE duet_motion)

# Through the C ABI, as DuetControlServer drives it, so this links the shared library it loads
duet_realtime_core_add_test(motion_lifecycle_tests MotionLifecycleTests.cpp)
target_link_libraries(motion_lifecycle_tests PRIVATE duet_realtime_core_shared)

# The rule DuetCANMaster matches an input change against. It lives in the shared protocol headers
# rather than in the controller so that it can be tested at all: the controller is built for an ARM
# target and reaches the rule through a firmware task. Links the protocol headers alone - the rule
# depends on nothing else, which is what makes it testable here.
duet_realtime_core_add_test(stop_rules_tests StopRulesTests.cpp)
target_link_libraries(stop_rules_tests PRIVATE duet_spi_protocol)

# DebugPrintf's line assembly and the LinkService that posts the lines to DuetControlServer
duet_realtime_core_add_test(log_tests LogTests.cpp)
target_link_libraries(log_tests PRIVATE duet_realtime_core)
