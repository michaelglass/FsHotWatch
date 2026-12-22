#!/usr/bin/env perl
# Record who sends the first SIGHUP to a process group.
#
#   perl scripts/record-sighup.pl <process group> <record file> < <stop pipe> > <ready pipe>
#
# scripts/ci-halves.sh runs this beside its halves (FSHW-80). It joins <process group>, prints
# `ready` and closes stdout once a SIGHUP would be recorded, and on the first SIGHUP writes two
# lines to <record file>: the sender's pid (0 for the kernel), then a phrase naming the sender. It
# ends when a line is written to <stop pipe>, which it never reads (recorders share one), or when
# its parent is gone.
#
# Stop it through the pipe, not by a signal, when the record matters (FSHW-143). macOS keeps one
# sender per process, not per signal: a second signal that arrives while the SIGHUP is pending
# replaces the sender this script is told. A SIGHUP pending when the pipe is written is handled
# before this script can read the pipe. SIGTERM still ends it, after a lookup in progress.
#
# Perl, because only a handler installed with SA_SIGINFO is told the sender, and neither bash nor
# Python's signal module exposes that on macOS. POSIX::SigAction does, when the handler is not
# deferred (`safe` left off), and perl is on macOS and on the CI image already.
#
# The kernel sends SIGHUP too (FSHW-144): to a process group that loses its last member with a
# parent elsewhere in the session while a member is stopped. macOS then gives the pid of the
# process that was exiting, which called no `kill`. A SIGCONT from pid 0 beside the SIGHUP tells
# the two apart: the kernel always sends the pair, and gives the pid with the first only. A
# process that sends the pair itself and is still there is named as the sender. (The
# signal's code does not: macOS gives 0 for both.) The command of a sender that has already exited
# stays unknown: the system does not keep it once the process is gone.
use strict;
use warnings;
use POSIX ();

my ($group, $record) = @ARGV;
my $parent = getppid();

# Refused when the group belongs to another session or is gone: nothing to record from here.
POSIX::setpgid(0, $group) or die "record-sighup: cannot join process group $group: $!\n";

sub describe {
    my ($pid) = @_;
    return "the kernel (pid 0), as when a terminal closes" if $pid == 0;
    my $line = `ps -ww -o stat=,command= -p $pid`;
    # A zombie has exited too; its parent just has not collected it.
    return "pid $pid, which had already exited" if $line !~ /^\s*([^Z\s]\S*)\s+(\S.*)/;
    return "pid $pid: $2";
}

my $continued_by;

sub hung_up {
    my ($signal, $info) = @_;
    $SIG{HUP} = 'IGNORE';    # only the first; `ps` inherits it
    my $pid = $info->{pid};
    my $sender = describe($pid);
    # The SIGCONT is sent within microseconds, and is delivered before or while this handler runs.
    select(undef, undef, undef, 0.1) if !defined $continued_by;
    if ($pid != 0 && defined $continued_by && $continued_by == 0 && $sender =~ /had already exited$/) {
        $sender = "the kernel, as when a process group is orphaned with a stopped process in it; the process exiting was $sender";
        $pid = 0;
    }
    open(my $out, '>', $record) or die "record-sighup: $record: $!\n";
    print $out "$pid\n$sender\n";
    close($out);
}

$SIG{TERM} = sub { exit 0 };
POSIX::sigaction(
    POSIX::SIGCONT(),
    POSIX::SigAction->new(sub { $continued_by = $_[1]{pid} }, POSIX::SigSet->new(), POSIX::SA_SIGINFO())
) or die "record-sighup: sigaction: $!\n";
POSIX::sigaction(
    POSIX::SIGHUP(),
    POSIX::SigAction->new(\&hung_up, POSIX::SigSet->new(POSIX::SIGTERM()), POSIX::SA_SIGINFO())
) or die "record-sighup: sigaction: $!\n";

my $stop_bits = '';
vec($stop_bits, fileno(STDIN), 1) = 1;

$| = 1;
print "ready\n";
close(STDOUT);
open(STDOUT, '>', '/dev/null');

while (getppid() == $parent) {
    last if select(my $readable = $stop_bits, undef, undef, 0.5) > 0;
}
